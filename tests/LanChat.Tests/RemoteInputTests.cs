using System.Collections.Concurrent;
using System.Drawing;
using System.Security.Cryptography;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms.Forms;
using Xunit;

namespace LanChat.Tests;

public sealed partial class RemoteScreenTests
{
    [Fact]
    public async Task PilotRemainsViewOnlyUntilLocalGrantAndKeepsViewingAfterImmediateRevoke()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret, "Synthetic Sharer");
        await using var viewer = new TestNode(cluster, secret, "Synthetic Viewer");
        var pair = await PairAsync(owner, viewer);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var end = new CancellationTokenSource();
        using var target = new SyntheticInputTarget();
        var chose = new TaskCompletionSource<IRemoteInputTarget?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rendered = 0;
        using var listen = Get(owner).Listen((offer, _) =>
        {
            Assert.True(offer.InputPilot);
            return Task.FromResult<RemoteScreenApproval?>(new RemoteScreenApproval(4, 4, () => new SyntheticFrame(), end.Token, () => { })
            {
                AskToControl = _ => { asked.TrySetResult(true); return chose.Task; }
            });
        });
        var input = new RemoteInputViewer();
        input.Ask();
        var running = Get(viewer).ViewPilotAsync(pair.Conversation, (_, _) =>
        {
            Interlocked.Increment(ref rendered);
            return Task.CompletedTask;
        }, input, wait.Token);
        try
        {
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.Available));
            Assert.True(Volatile.Read(ref rendered) > 0);
            Assert.False(asked.Task.IsCompleted);
            input.Ask();
            await TestNode.WaitUntilAsync(() => Task.FromResult(asked.Task.IsCompleted));
            input.Queue(new(RemoteInputKind.Character, Value: 'đ'));
            Assert.Empty(target.Events);
            chose.SetResult(target);
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.Granted));
            input.Queue(new(RemoteInputKind.Click, 2, 3));
            input.Queue(new(RemoteInputKind.Character, Value: 'ệ'));
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.Events.Count == 2));
            Assert.Equal(new RemoteInput[] { new(RemoteInputKind.Click, 2, 3), new(RemoteInputKind.Character, Value: 'ệ') }, target.Events.ToArray());
            target.Stop();
            input.Queue(new(RemoteInputKind.Character, Value: 'X'));
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.Ended));
            input.Ask();
            Assert.Equal(RemotePilotStatus.Ended, input.Status);
            Assert.False(running.IsCompleted);
            Assert.Equal(2, target.Events.Count);
        }
        finally
        {
            wait.Cancel();
            _ = await Record.ExceptionAsync(() => running);
        }
    }
}

public sealed class RemoteInputTests
{
    [Fact]
    public void ViewerQueuesOnlyGrantedInputAndFlushesOnLocalStop()
    {
        var input = new RemoteInputViewer();
        var epoch = Guid.NewGuid();
        input.Queue(new(RemoteInputKind.Click, 10, 20));
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
        input.Mark(RemotePilotStatus.Available, Guid.Empty);
        input.Ask();
        Assert.Equal(RemotePilotOperation.Ask, input.Take().Operation);
        input.Mark(RemotePilotStatus.Granted, epoch);
        for (var i = 0; i < 40; i++) input.Queue(new(RemoteInputKind.Character, Value: 'à'));
        var reply = input.Take();
        Assert.Equal(epoch, reply.Grant);
        Assert.Equal(RemoteInputViewer.MaxBatch, reply.Inputs.Length);
        input.Stop();
        Assert.Equal(RemotePilotOperation.Stop, input.Take().Operation);
        input.Mark(RemotePilotStatus.Granted, epoch);
        Assert.Equal(RemotePilotStatus.Ended, input.Status);
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
    }

    [Fact]
    public async Task HostIgnoresInputWithAbsentOrOtherGrantAndAfterRevoke()
    {
        using var target = new SyntheticInputTarget();
        using var host = new RemoteInputOwner(_ => Task.FromResult<IRemoteInputTarget?>(target), CancellationToken.None);
        var command = RemoteInputWire.Encode(new(RemotePilotOperation.Input, Guid.NewGuid(), [new(RemoteInputKind.Click, 0, 0)]));
        Task Send(Guid epoch) => host.ReceiveAsync(new((byte)RemotePilotOperation.Input, epoch), command, 10, 10, CancellationToken.None);
        await Send(Guid.NewGuid());
        Assert.Empty(target.Events);
        await host.ReceiveAsync(new((byte)RemotePilotOperation.Ask, Guid.Empty), new(Array.Empty<byte>()), 10, 10, CancellationToken.None);
        await TestNode.WaitUntilAsync(() => Task.FromResult(host.Status().Kind == (byte)RemotePilotStatus.Granted));
        var epoch = host.Status().Id;
        Assert.NotEqual(Guid.Empty, epoch);
        await Send(Guid.NewGuid());
        Assert.Empty(target.Events);
        await Send(epoch);
        Assert.Single(target.Events);
        target.Stop();
        await Send(epoch);
        Assert.Equal((byte)RemotePilotStatus.Ended, host.Status().Kind);
        Assert.Single(target.Events);
    }

    [Fact]
    public async Task StopDuringSecondPromptCancelsApprovalWithoutActivating()
    {
        var begun = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new RemoteInputOwner(async cancel =>
        {
            begun.SetResult(true);
            using var stop = cancel.Register(() => closed.TrySetResult(true));
            await closed.Task;
            return null;
        }, CancellationToken.None);
        var empty = new ArraySegment<byte>(Array.Empty<byte>());
        await host.ReceiveAsync(new((byte)RemotePilotOperation.Ask, Guid.Empty), empty, 10, 10, CancellationToken.None);
        await TestNode.WaitUntilAsync(() => Task.FromResult(begun.Task.IsCompleted));
        await host.ReceiveAsync(new((byte)RemotePilotOperation.Stop, Guid.Empty), empty, 10, 10, CancellationToken.None);
        Assert.True(closed.Task.IsCompleted);
        Assert.Equal(new RemoteScreenPackets.Meta((byte)RemotePilotStatus.Ended, Guid.Empty), host.Status());
    }

    [Fact]
    public async Task PacketAuthenticatesGrantAndOperationAndRejectsReplay()
    {
        var key = FrameworkIO.RandomBytes(32);
        using var send = new RemoteScreenPackets(key, 20, RemoteInputWire.Maximum, pilot: true);
        var command = RemoteInputWire.Encode(new(RemotePilotOperation.Input, Guid.NewGuid(), [new(RemoteInputKind.Character, Value: 'ệ')]));
        var meta = new RemoteScreenPackets.Meta((byte)RemotePilotOperation.Input, Guid.NewGuid());
        using var wire = new MemoryStream();
        await send.WriteAsync(wire, command, CancellationToken.None, meta: meta);
        var signed = wire.ToArray();
        wire.Position = 0;
        using var normal = new RemoteScreenPackets(key, 20, RemoteInputWire.Maximum, pilot: true);
        var read = await normal.ReadAsync(wire, CancellationToken.None);
        Assert.Equal(meta, normal.Metadata);
        Assert.Equal('ệ', (char)RemoteInputWire.Decode(read)[0].Value);
        wire.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => normal.ReadAsync(wire, CancellationToken.None));
        signed[13] ^= 1;
        using var changed = new RemoteScreenPackets(key, 20, RemoteInputWire.Maximum, pilot: true);
        using var edited = new MemoryStream(signed);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => changed.ReadAsync(edited, CancellationToken.None));
    }

    [Fact]
    public void FixedInputSetRejectsControlCharactersUnknownOpsAndInvalidCoordinates()
    {
        Assert.False(new RemoteInput(RemoteInputKind.Character, Value: 1).Valid);
        Assert.False(new RemoteInput(RemoteInputKind.Character, Value: 0xD800).Valid);
        Assert.False(new RemoteInput(RemoteInputKind.Click, 1920, 1079).Valid);
        Assert.False(new RemoteInput(RemoteInputKind.Scroll, 10, 10, 127).Valid);
        Assert.False(new RemoteInput((RemoteInputKind)255).Valid);
        Assert.Throws<InvalidDataException>(() => RemoteInputWire.Decode(new ArraySegment<byte>(new byte[RemoteInputWire.Maximum + 1])));
        Assert.Throws<InvalidDataException>(() => RemoteInputWire.Decode(new ArraySegment<byte>(new byte[7])));
    }

    [Fact]
    public void PilotOnlyOffersKnownNotepadEditorsAndIgnoresLetterboxClicks()
    {
        Assert.True(NativeNoteTarget.IsInboxNotepad(@"C:\Windows\System32\notepad.exe", @"C:\Windows", @"C:\Program Files"));
        Assert.True(NativeNoteTarget.IsInboxNotepad(@"C:\Program Files\WindowsApps\Microsoft.WindowsNotepad_1.0_x64__8wekyb3d8bbwe\Notepad\Notepad.exe",
            @"C:\Windows", @"C:\Program Files"));
        Assert.False(NativeNoteTarget.IsInboxNotepad(@"C:\Users\Sample\Downloads\notepad.exe", @"C:\Windows", @"C:\Program Files"));
        Assert.False(NativeNoteTarget.IsInboxNotepad(@"C:\Windows\System32\cmd.exe", @"C:\Windows", @"C:\Program Files"));
        Assert.True(NativeNoteTarget.IsAllowedEditClass("Edit"));
        Assert.False(NativeNoteTarget.IsAllowedEditClass("Button"));
        Assert.False(RemoteScreenViewer.TryMap(new Size(100, 100), new Size(1920, 1080), new Point(20, 10), out _));
        Assert.True(RemoteScreenViewer.TryMap(new Size(100, 100), new Size(1920, 1080), new Point(50, 50), out var pixel));
        Assert.Equal(new Point(960, 540), pixel);
    }
}

internal sealed class SyntheticInputTarget : IRemoteInputTarget
{
    private readonly CancellationTokenSource _stop = new();
    private int _disposed;
    internal SyntheticInputTarget() { Revoked = _stop.Token; }
    public CancellationToken Revoked { get; }
    internal ConcurrentQueue<RemoteInput> Events { get; } = new();
    public Task<bool> DispatchAsync(RemoteInput input, CancellationToken grant)
    {
        if (grant.IsCancellationRequested || Revoked.IsCancellationRequested) return Task.FromResult(false);
        Events.Enqueue(input);
        return Task.FromResult(true);
    }
    internal void Stop() { if (!Revoked.IsCancellationRequested) _stop.Cancel(); }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Stop();
        _stop.Dispose();
    }
}
