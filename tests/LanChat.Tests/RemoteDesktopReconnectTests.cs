using System.Collections.Concurrent;
using System.Net.Sockets;
using LanChat.Application;
using LanChat.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed partial class RemoteScreenTests
{
    [Fact]
    public void DesktopReconnectGraceIsBoundedToOneMinuteForApprovedSessions()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), RemoteScreenService.DefaultDesktopReconnectGrace);
    }

    [Fact]
    public async Task DesktopReconnectsSameApprovedSessionWithFreshFullImageAndNoQueuedInput()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var target = new PausingDesktopFixture();
        var ownerService = owner.Host.Services.GetRequiredService<RemoteScreenService>();
        var viewerService = viewer.Host.Services.GetRequiredService<RemoteScreenService>();
        var initial = NewSignal<TcpClient>(); var restored = NewSignal<TcpClient>(); var restoredAgain = NewSignal<TcpClient>();
        var gone = NewSignal<bool>(); var closed = NewSignal<bool>();
        var openings = 0; var offers = 0; var links = 0; var frameCount = 0; var permit = 0;
        ownerService.DesktopChannelForTests = socket =>
        {
            var count = Interlocked.Increment(ref links);
            if (count == 1) initial.TrySetResult(socket);
            else if (count == 2) restored.TrySetResult(socket);
            else restoredAgain.TrySetResult(socket);
        };
        viewerService.PermitDesktopResumeForTests = () => Volatile.Read(ref permit) == 1;
        using var listener = Get(owner).Listen((_, _) =>
        {
            Interlocked.Increment(ref offers);
            return Task.FromResult<RemoteScreenApproval?>(new RemoteScreenApproval(8, 8,
                () => new SyntheticFrame(), stop.Token, () => closed.TrySetResult(true))
            {
                OpenDesktop = () => { Interlocked.Increment(ref openings); return target; }
            });
        });
        var input = new RemoteInputViewer(desktop: true);
        input.DesktopStatusChanged += status =>
        {
            if (status == RemotePilotStatus.Reconnecting)
            {
                input.Queue(new(RemoteInputKind.KeyDown, Value: 45));
                gone.TrySetResult(true);
            }
        };
        var run = Get(viewer).ViewDesktopAsync(pair.Conversation, (frame, _) =>
        {
            Assert.Equal(42, frame.Pixels[0]); Interlocked.Increment(ref frameCount);
            return Task.CompletedTask;
        }, input, null, deadline.Token);
        try
        {
            var oldSocket = await DesktopSignal(initial.Task, run);
            input.Queue(new(RemoteInputKind.KeyDown, Value: 29));
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.Inputs.Count == 1));
            oldSocket.Close();
            await DesktopSignal(gone.Task, run);
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.ChannelPauses == 1));
            Assert.Equal(RemotePilotStatus.Reconnecting, input.Status);
            Assert.False(closed.Task.IsCompleted);
            input.Queue(new(RemoteInputKind.KeyUp, Value: 29));
            Volatile.Write(ref permit, 1);
            var secondSocket = await DesktopSignal(restored.Task, run);
            Assert.NotSame(oldSocket, secondSocket);
            Assert.Equal(RemotePilotStatus.Granted, input.Status);
            Assert.True(frameCount >= 2); // Required independent full image on the replacement channel.
            input.Queue(new(RemoteInputKind.KeyDown, Value: 31));
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.Inputs.Count == 2));
            Assert.Equal(new[] { 29, 31 }, target.Inputs.Select(x => x.Value).ToArray());
            // A second ordinary network interruption still belongs to the same live lease.
            Volatile.Write(ref permit, 0);
            var priorGrant = input.CurrentDesktopGrant;
            secondSocket.Close();
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.ChannelPauses == 2 && input.Status == RemotePilotStatus.Reconnecting));
            Assert.False(closed.Task.IsCompleted);
            input.Queue(new(RemoteInputKind.KeyDown, Value: 46), priorGrant);
            Volatile.Write(ref permit, 1);
            Assert.NotSame(secondSocket, await DesktopSignal(restoredAgain.Task, run));
            Assert.Equal(RemotePilotStatus.Granted, input.Status);
            Assert.NotEqual(priorGrant, input.CurrentDesktopGrant);
            input.Queue(new(RemoteInputKind.KeyDown, Value: 47), priorGrant);
            input.Queue(new(RemoteInputKind.KeyDown, Value: 32), input.CurrentDesktopGrant);
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.Inputs.Count == 3));
            Assert.Equal(new[] { 29, 31, 32 }, target.Inputs.Select(x => x.Value).ToArray());
            Assert.Equal(1, offers);
            Assert.Equal(1, openings);
            stop.Cancel();
            Assert.NotNull(await Record.ExceptionAsync(() => run));
            await DesktopSignal(closed.Task, Task.Delay(10000));
            Assert.Equal(3, links);
        }
        finally { deadline.Cancel(); _ = await Record.ExceptionAsync(() => run); }
    }

    [Fact]
    public async Task DesktopRecoversWhenFirstDisplayedFrameAcknowledgementIsLost()
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var target = new PausingDesktopFixture();
        var original = NewSignal<TcpClient>();
        var restored = NewSignal<TcpClient>();
        var frames = 0; var offers = 0;
        var service = owner.Host.Services.GetRequiredService<RemoteScreenService>();
        service.DesktopAcceptedSocketForTests = socket => original.TrySetResult(socket);
        service.DesktopChannelForTests = socket => restored.TrySetResult(socket);
        using var listen = Get(owner).Listen((_, _) =>
        {
            Interlocked.Increment(ref offers);
            return Task.FromResult<RemoteScreenApproval?>(new RemoteScreenApproval(4, 4,
                () => new SyntheticFrame(), stop.Token, () => { }) { OpenDesktop = () => target });
        });
        var input = new RemoteInputViewer(desktop: true);
        var running = Get(viewer).ViewDesktopAsync(pair.Conversation, async (_, _) =>
        {
            if (Interlocked.Increment(ref frames) == 1) (await original.Task).Close();
        }, input, null, deadline.Token);
        try
        {
            Assert.NotSame(await original.Task, await DesktopSignal(restored.Task, running));
            Assert.Equal(1, offers);
            Assert.Equal(1, target.ChannelPauses);
            Assert.True(frames >= 2);
            Assert.Equal(RemotePilotStatus.Granted, input.Status);
        }
        finally { deadline.Cancel(); _ = await Record.ExceptionAsync(() => running); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DesktopExpiredReconnectOrLocalRevocationEndsOriginalSession(bool localRevoke)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        using var target = new PausingDesktopFixture();
        var ownerService = owner.Host.Services.GetRequiredService<RemoteScreenService>();
        var viewerService = viewer.Host.Services.GetRequiredService<RemoteScreenService>();
        ownerService.DesktopReconnectGraceForTests = TimeSpan.FromMilliseconds(1200);
        viewerService.DesktopReconnectGraceForTests = TimeSpan.FromMilliseconds(1800);
        viewerService.PermitDesktopResumeForTests = () => false;
        var first = NewSignal<TcpClient>(); var closed = NewSignal<bool>(); var paused = NewSignal<bool>();
        var links = 0; var opens = 0;
        ownerService.DesktopChannelForTests = socket => { Interlocked.Increment(ref links); first.TrySetResult(socket); };
        using var listen = Get(owner).Listen((_, _) =>
        {
            Interlocked.Increment(ref opens);
            return Task.FromResult<RemoteScreenApproval?>(new RemoteScreenApproval(4, 4,
                () => new SyntheticFrame(), stop.Token, () => closed.TrySetResult(true))
            {
                OpenDesktop = () => target,
                DesktopStatusChanged = state => { if (state == RemotePilotStatus.Reconnecting) paused.TrySetResult(true); }
            });
        });
        var input = new RemoteInputViewer(desktop: true);
        var running = Get(viewer).ViewDesktopAsync(pair.Conversation, (_, _) => Task.CompletedTask, input, null, deadline.Token);
        try
        {
            (await DesktopSignal(first.Task, running)).Close();
            await DesktopSignal(paused.Task, running);
            Assert.False(closed.Task.IsCompleted);
            if (localRevoke) stop.Cancel();
            await DesktopSignal(closed.Task, Task.Delay(8000));
            viewerService.PermitDesktopResumeForTests = null;
            Assert.NotNull(await Record.ExceptionAsync(() => running));
            Assert.Equal(RemotePilotStatus.Ended, input.Status);
            Assert.Equal(1, opens);
            Assert.Equal(1, links);
            Assert.Empty(target.Inputs);
        }
        finally { deadline.Cancel(); _ = await Record.ExceptionAsync(() => running); }
    }

    [Fact]
    public async Task DesktopProtectedStatusCanPrecedeFirstImageButNoResumeIsAvailableBeforeIt()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var target = new PausingDesktopFixture { Access = RemoteDesktopAccess.ScreenBlocked };
        var ownerService = owner.Host.Services.GetRequiredService<RemoteScreenService>();
        var accepted = NewSignal<TcpClient>(); var hidden = NewSignal<bool>(); var closed = NewSignal<bool>();
        var captureOpens = 0; var frames = 0; var reconnectStates = 0;
        ownerService.DesktopAcceptedSocketForTests = socket => accepted.TrySetResult(socket);
        using var listen = Get(owner).Listen((_, _) => Task.FromResult<RemoteScreenApproval?>(
            new RemoteScreenApproval(4, 4, () => { Interlocked.Increment(ref captureOpens); return new SyntheticFrame(); }, stop.Token,
                () => closed.TrySetResult(true)) { OpenDesktop = () => target }));
        var input = new RemoteInputViewer(desktop: true);
        input.DesktopStatusChanged += status =>
        {
            if (status == RemotePilotStatus.PausedDesktop) hidden.TrySetResult(true);
            else if (status == RemotePilotStatus.Reconnecting) Interlocked.Increment(ref reconnectStates);
        };
        var running = Get(viewer).ViewDesktopAsync(pair.Conversation, (_, _) =>
        {
            Interlocked.Increment(ref frames); return Task.CompletedTask;
        }, input, null, deadline.Token);
        try
        {
            var socket = await DesktopSignal(accepted.Task, running);
            await DesktopSignal(hidden.Task, running);
            Assert.Equal(0, captureOpens);
            Assert.Equal(0, frames);
            socket.Close();
            Assert.NotNull(await Record.ExceptionAsync(() => running));
            await DesktopSignal(closed.Task, Task.Delay(5000));
            Assert.Equal(0, target.ChannelPauses);
            Assert.Equal(0, reconnectStates);
        }
        finally { deadline.Cancel(); _ = await Record.ExceptionAsync(() => running); }
    }

    [Fact]
    public async Task DesktopPausedPointerDiscardsRestOfBatchThenProtectedPauseNeedsLocalResume()
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var stop = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        using var target = new PausingDesktopFixture();
        var opens = 0; var frames = 0;
        using var listen = Get(owner).Listen((_, _) => Task.FromResult<RemoteScreenApproval?>(
            new RemoteScreenApproval(4, 4, () => { Interlocked.Increment(ref opens); return new SyntheticFrame(); }, stop.Token, () => { })
            { OpenDesktop = () => target }));
        var input = new RemoteInputViewer(desktop: true);
        var run = Get(viewer).ViewDesktopAsync(pair.Conversation, (_, _) =>
        {
            Interlocked.Increment(ref frames); return Task.CompletedTask;
        }, input, null, deadline.Token);
        try
        {
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.Granted));
            target.DenyNext = 1;
            input.Queue(new(RemoteInputKind.ButtonDown, 1, 1, 1));
            input.Queue(new(RemoteInputKind.KeyDown, Value: 29));
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.PausedInput));
            Assert.Empty(target.Inputs);
            input.Queue(new(RemoteInputKind.KeyUp, Value: 29));
            var pausedAt = frames;
            target.Access = RemoteDesktopAccess.Allowed;
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.Granted && Volatile.Read(ref frames) > pausedAt));
            Assert.Empty(target.Inputs);
            Assert.Equal(1, opens);
            target.Access = RemoteDesktopAccess.ScreenBlocked;
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.PausedDesktop));
            var before = frames;
            target.Access = RemoteDesktopAccess.AwaitingLocalResume;
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.AwaitingLocalResume));
            Assert.Equal(before, frames);
            Assert.Equal(1, opens);
            target.Access = RemoteDesktopAccess.Allowed;
            await TestNode.WaitUntilAsync(() => Task.FromResult(input.Status == RemotePilotStatus.Granted));
            Assert.True(frames > before);
            Assert.Equal(2, opens);
            input.Queue(new(RemoteInputKind.KeyDown, Value: 30));
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.Inputs.Count == 1));
            Assert.Equal(30, Assert.Single(target.Inputs).Value);
        }
        finally { deadline.Cancel(); _ = await Record.ExceptionAsync(() => run); }
    }

    private static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static async Task<T> DesktopSignal<T>(Task<T> expected, Task competing)
    {
        var finished = await Task.WhenAny(expected, competing, Task.Delay(9000));
        Assert.True(ReferenceEquals(expected, finished), competing.Exception?.ToString() ?? $"Expected signal missing; competing task: {competing.Status}.");
        return await expected;
    }

    private sealed class PausingDesktopFixture : IRemoteDesktopInputTarget
    {
        private readonly CancellationTokenSource _end = new();
        private int _access, _channelPauses, _dispose;
        internal int DenyNext;
        internal ConcurrentQueue<RemoteInput> Inputs { get; } = new();
        internal int ChannelPauses => Volatile.Read(ref _channelPauses);
        internal RemoteDesktopAccess Access { get => (RemoteDesktopAccess)Volatile.Read(ref _access); set => Volatile.Write(ref _access, (int)value); }
        public CancellationToken Revoked => _end.Token;
        public RemoteDesktopAccess Probe() => Access;
        public void OnChannelPaused() => Interlocked.Increment(ref _channelPauses);
        public void OnScreenBlocked() => Access = RemoteDesktopAccess.ScreenBlocked;
        public Task<bool> DispatchAsync(RemoteInput command, CancellationToken ct)
        {
            if (ct.IsCancellationRequested || Access != RemoteDesktopAccess.Allowed) return Task.FromResult(false);
            if (Interlocked.Exchange(ref DenyNext, 0) != 0)
            {
                Access = RemoteDesktopAccess.InputBlocked;
                return Task.FromResult(false);
            }
            Inputs.Enqueue(command);
            return Task.FromResult(true);
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _dispose, 1) == 0) { _end.Cancel(); _end.Dispose(); }
        }
    }
}
