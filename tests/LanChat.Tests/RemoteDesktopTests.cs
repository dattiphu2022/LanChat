using System.Drawing;
using System.Security.Cryptography;
using System.Text;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms.Forms;
using Xunit;

namespace LanChat.Tests;

public sealed partial class RemoteScreenTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopRequiresSamePeerAndLocalApprovalAndPasswordBeforeCapture(bool correct)
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var owner = new TestNode(cluster, secret);
        await using var viewer = new TestNode(cluster, secret);
        var pair = await PairAsync(owner, viewer);
        using var time = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var localStop = new CancellationTokenSource();
        var presented = new TaskCompletionSource<RemoteScreenOffer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var consent = new TaskCompletionSource<RemoteScreenApproval?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frameSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opened = 0; var openedInput = 0;
        using var target = new SyntheticInputTarget();
        var pass = Encoding.UTF8.GetBytes("password-Đúng-401");
        var guess = correct ? pass : Encoding.UTF8.GetBytes("password-wrong-401");
        var salt = FrameworkIO.RandomBytes(RemoteDesktopSession.SaltBytes);
        var verifier = RemoteDesktopAuthentication.Derive(pass, salt);
        var bound = await Get(owner).GetDesktopPeerAsync(pair.Conversation, time.Token);
        using var listener = Get(owner).Listen((offer, _) => { presented.TrySetResult(offer); return consent.Task; });
        var state = new RemoteInputViewer(desktop: true);
        var running = Get(viewer).ViewDesktopAsync(pair.Conversation, (frame, _) =>
        {
            Assert.Equal((1920, 1080), (frame.Width, frame.Height));
            frameSeen.TrySetResult(true);
            return Task.CompletedTask;
        }, state, guess, time.Token);
        try
        {
            Assert.Same(presented.Task, await Task.WhenAny(presented.Task, running, Task.Delay(10000)));
            var offer = await presented.Task;
            Assert.True(offer.Desktop);
            Assert.Equal(pair.Conversation, offer.ConversationId);
            Assert.Equal(bound.Node, offer.ViewerNodeId);
            Assert.Equal(bound.Binding, offer.DesktopBinding);
            Assert.Equal(0, Volatile.Read(ref opened));
            state.Queue(new(RemoteInputKind.KeyDown, Value: 30));
            Assert.Empty(target.Events);

            consent.SetResult(new RemoteScreenApproval(1920, 1080, () => { Interlocked.Increment(ref opened); return new SyntheticFrame(); },
                localStop.Token, () => closed.TrySetResult(true))
            {
                DesktopSalt = salt,
                DesktopVerifier = verifier,
                DesktopMinutes = 0,
                OpenDesktop = () => { Interlocked.Increment(ref openedInput); return target; }
            });

            if (!correct)
            {
                Assert.NotNull(await Record.ExceptionAsync(() => running));
                Assert.Same(closed.Task, await Task.WhenAny(closed.Task, Task.Delay(7000)));
                Assert.Equal(0, Volatile.Read(ref opened));
                Assert.Equal(0, Volatile.Read(ref openedInput));
                Assert.False(frameSeen.Task.IsCompleted);
                Assert.Empty(target.Events);
                return;
            }

            Assert.Same(frameSeen.Task, await Task.WhenAny(frameSeen.Task, running, Task.Delay(10000)));
            await TestNode.WaitUntilAsync(() => Task.FromResult(state.Status == RemotePilotStatus.Granted));
            var commands = new RemoteInput[]
            {
                new(RemoteInputKind.KeyDown, Value: 29), new(RemoteInputKind.KeyDown, Value: 46),
                new(RemoteInputKind.KeyUp, Value: 46), new(RemoteInputKind.KeyUp, Value: 29),
                new(RemoteInputKind.ButtonDown, 20, 20, 1), new(RemoteInputKind.PointerMove, 22, 24),
                new(RemoteInputKind.ButtonUp, 22, 24, 1), new(RemoteInputKind.HorizontalWheel, 22, 24, -120)
            };
            foreach (var command in commands) state.Queue(command);
            await TestNode.WaitUntilAsync(() => Task.FromResult(target.Events.Count == commands.Length));
            Assert.Equal(commands, target.Events.ToArray());
            localStop.Cancel();
            Assert.NotNull(await Record.ExceptionAsync(() => running));
            Assert.Same(closed.Task, await Task.WhenAny(closed.Task, Task.Delay(7000)));
            state.Queue(new(RemoteInputKind.KeyDown, Value: 31));
            Assert.Equal(commands, target.Events.ToArray());
            Assert.Equal(1, opened);
            Assert.Equal(1, openedInput);
            Assert.All(verifier, value => Assert.Equal(0, value));
        }
        finally { time.Cancel(); consent.TrySetResult(null); _ = await Record.ExceptionAsync(() => running); }
    }

    [Fact]
    public async Task DesktopPacketEpochRotatesAcrossCounterAndKeepsOldModeDistinct()
    {
        var key = FrameworkIO.RandomBytes(32);
        using var writer = new RemoteScreenPackets(key, 120, 2, pilot: true, desktop: true);
        using var reader = new RemoteScreenPackets(key, 120, 2, pilot: true, desktop: true);
        using var legacy = new RemoteScreenPackets(key, 120, 2, pilot: true);
        using var buffer = new MemoryStream();
        var payload = new ArraySegment<byte>(new byte[] { 7, 14 });
        for (var i = 0; i <= 16_384; i++) await writer.WriteAsync(buffer, payload, default);
        buffer.Position = 0;
        await Assert.ThrowsAnyAsync<CryptographicException>(() => legacy.ReadAsync(buffer, default));
        buffer.Position = 0;
        for (var i = 0; i <= 16_384; i++) Assert.Equal(payload.ToArray(), (await reader.ReadAsync(buffer, default)).ToArray());
    }
}

public sealed class RemoteDesktopInvariantTests
{
    [Fact]
    public void LocalArmOnlyMatchesOnePinnedPeerAndCurrentChatThenRequiresRearm()
    {
        var conversation = Guid.NewGuid();
        var peer = new RemoteDesktopPeer(Guid.NewGuid(), "bound-fingerprint");
        var display = new DesktopShareDisplay("monitor-fixture", new Rectangle(-1920, 0, 1920, 1080));
        using var arm = new DesktopArm(conversation, peer, 0, null, display);
        var offer = new RemoteScreenOffer(conversation, peer.Node, "Demo", InputPilot: true, Desktop: true, DesktopBinding: peer.Binding);
        Assert.Equal(display, arm.Display);
        Assert.True(arm.Matches(offer, conversation));
        Assert.False(arm.TryTakeVerifier(out _));
        Assert.False(arm.TryTake(offer, Guid.NewGuid()));
        Assert.False(arm.TryTake(offer with { ViewerNodeId = Guid.NewGuid() }, conversation));
        Assert.False(arm.TryTake(offer with { DesktopBinding = "different" }, conversation));
        Assert.False(arm.TryTake(offer with { Desktop = false }, conversation));
        Assert.True(arm.TryTake(offer, conversation));
        Assert.False(arm.TryTake(offer, conversation));
        Assert.True(arm.TryTakeVerifier(out var proof));
        Assert.Null(proof.Salt);
        Assert.Null(proof.Verifier);
        Assert.False(arm.TryTakeVerifier(out _));
        Assert.True(DesktopArm.Fresh(1, 120 * System.Diagnostics.Stopwatch.Frequency));
        Assert.False(DesktopArm.Fresh(1, 1 + 120 * System.Diagnostics.Stopwatch.Frequency));
    }

    [Fact]
    public void DisplayApprovalDoesNotMoveToSameSizeMonitorOrDifferentGeometry()
    {
        var bounds = new Rectangle(-1920, 0, 1920, 1080);
        var display = new DesktopShareDisplay("monitor-fixture", bounds);
        Assert.True(display.Matches("MONITOR-FIXTURE", bounds));
        Assert.False(display.Matches("different", bounds));
        Assert.False(display.Matches("monitor-fixture", new Rectangle(0, 0, 1920, 1080)));
        Assert.False(display.Matches("monitor-fixture", new Rectangle(-1920, 0, 1920, 1200)));
    }

    [Fact]
    public void RawInputIsBoundedAndOverflowNeutralizesWithoutEnding()
    {
        var input = new RemoteInputViewer(desktop: true);
        var id = Guid.NewGuid();
        input.Mark(RemotePilotStatus.Granted, id);
        input.Queue(new(RemoteInputKind.Character, Value: 'A'));
        for (var i = 0; i < 100; i++) input.Queue(new(RemoteInputKind.PointerMove, i, 0));
        Assert.Equal(new RemoteInput(RemoteInputKind.PointerMove, 99, 0), Assert.Single(input.Take().Inputs));
        input.Queue(new(RemoteInputKind.KeyDown, Value: 29));
        input.Queue(new(RemoteInputKind.ReleaseAll));
        Assert.Equal(RemoteInputKind.ReleaseAll, Assert.Single(input.Take().Inputs).Kind);
        for (var i = 0; i < 16; i++) input.Queue(new(RemoteInputKind.KeyDown, Value: 30));
        input.Queue(new(RemoteInputKind.KeyUp, Value: 30));
        input.Queue(new(RemoteInputKind.KeyDown, Value: 31)); // Cannot overtake the mandatory release.
        Assert.Equal(RemotePilotStatus.Granted, input.Status);
        var reset = input.Take();
        Assert.Equal(RemotePilotOperation.Input, reset.Operation);
        Assert.Equal(id, reset.Grant);
        Assert.Equal(RemoteInputKind.ReleaseAll, Assert.Single(reset.Inputs).Kind);
        Assert.Equal(RemotePilotOperation.None, input.Take().Operation);
        input.Queue(new(RemoteInputKind.KeyDown, Value: 32));
        Assert.Equal(32, Assert.Single(input.Take().Inputs).Value);
        input.Stop();
        Assert.Equal(RemotePilotOperation.Stop, input.Take().Operation);
        Assert.False(new RemoteInput(RemoteInputKind.KeyDown, Value: 512).Valid);
        Assert.False(new RemoteInput(RemoteInputKind.PointerMove, 1920, 0).Valid);
    }

    [Fact]
    public void DesktopIntegrityRequiresOrdinaryNonElevatedTokenWithoutUiAccess()
    {
        Assert.True(DesktopIntegrity.IsOrdinary(false, false, 0x2000));
        Assert.False(DesktopIntegrity.IsOrdinary(true, false, 0x2000));
        Assert.False(DesktopIntegrity.IsOrdinary(false, true, 0x2000));
        Assert.False(DesktopIntegrity.IsOrdinary(false, false, 0x3000));
        Assert.False(DesktopIntegrity.IsOrdinary(false, false, 0x1000));
    }

    [Fact]
    public void DesktopCoordinatesHandleMixedOriginsWithoutInjecting()
    {
        var desk = new Rectangle(-1440, -100, 4000, 2100);
        Assert.Equal(Point.Empty, InteractiveDesktopTarget.Absolute(desk.Location, desk));
        Assert.Equal(new Point(65535, 65535), InteractiveDesktopTarget.Absolute(new Point(desk.Right - 1, desk.Bottom - 1), desk));
        Assert.Equal(Environment.Is64BitProcess ? 40 : 28, InteractiveDesktopTarget.NativeInputSize);
        Assert.Equal(new Point(32767, 32767), InteractiveDesktopTarget.Absolute(new Point(0, 0), new Rectangle(-100, -100, 201, 201)));
    }

    [Fact]
    public void ReusablePasswordIsDpapiProtectedAndBoundToPeerAndChatThenDeletable()
    {
        var temp = Path.Combine(Path.GetTempPath(), "LanChat-DesktopVerifier-" + Guid.NewGuid().ToString("N"));
        var store = new RemoteDesktopCredentialStore(temp);
        var chat = Guid.NewGuid();
        var peer = new RemoteDesktopPeer(Guid.NewGuid(), "test-peer-pinned");
        var password = Encoding.UTF8.GetBytes("Only approved peer sees this pass");
        try
        {
            using var credential = RemoteDesktopCredential.Create(password);
            store.Save(chat, peer, credential);
            Assert.True(store.Has(chat));
            Assert.False(store.Has(Guid.NewGuid()));
            using var loaded = store.Load(chat, peer);
            Assert.Equal(credential.Salt, loaded.Salt);
            Assert.Equal(credential.CopyVerifier(), loaded.CopyVerifier());
            Assert.ThrowsAny<CryptographicException>(() => store.Load(chat, peer with { Binding = "rotated-pinned-key" }));
            Assert.ThrowsAny<CryptographicException>(() => store.Load(chat, peer with { Node = Guid.NewGuid() }));
            var stored = File.ReadAllBytes(Path.Combine(temp, "remote-desktop", chat.ToString("N") + ".dpapi"));
            Assert.DoesNotContain(Encoding.UTF8.GetString(password), Encoding.UTF8.GetString(stored));
            Assert.NotEqual(credential.CopyVerifier(), stored);
            store.Delete(chat);
            Assert.False(store.Has(chat));
        }
        finally
        {
            store.Delete(chat);
            var subdir = Path.Combine(temp, "remote-desktop");
            if (Directory.Exists(subdir)) Directory.Delete(subdir);
            if (Directory.Exists(temp)) Directory.Delete(temp);
        }
    }

    [Fact]
    public void QuickDurationOptionsAndPasswordProofAreSessionBound()
    {
        foreach (var valid in new[] { 0, 5, 10, 15, 20, 30, 40, 60, 120, 180, 240, 1440 })
            Assert.True(RemoteDesktopSession.ValidDuration(valid));
        foreach (var invalid in new[] { int.MinValue, -1, 1, 6, 50, 1000, 1439, 1441, int.MaxValue })
            Assert.False(RemoteDesktopSession.ValidDuration(invalid));
        var key = FrameworkIO.RandomBytes(32);
        var verifier = FrameworkIO.RandomBytes(32);
        var session = Guid.NewGuid();
        var proof = RemoteDesktopAuthentication.Prove(key, session, verifier);
        var copy = (byte[])proof.Clone();
        Assert.False(RemoteDesktopAuthentication.Verify(key, Guid.NewGuid(), verifier, new ArraySegment<byte>(copy)));
        Assert.All(copy, value => Assert.Equal(0, value));
        Assert.True(RemoteDesktopAuthentication.Verify(key, session, verifier, new ArraySegment<byte>(proof)));
        Assert.All(proof, value => Assert.Equal(0, value));
    }
}

public sealed partial class WindowsUiTests
{
    [Fact]
    public Task RemoteDesktopDayOptionIsExplicitEvenWithSavedPassword() => OnUi(_ =>
    {
        var peer = new RemoteDesktopPeer(Guid.NewGuid(), "fixture");
        using var options = new RemoteDesktopOptions("Máy thử", owner: true, hasSaved: true, verifiedPeer: peer);
        var duration = Children(options).OfType<System.Windows.Forms.ComboBox>().Single(box =>
            box.AccessibleName == "Thời lượng điều khiển");
        Assert.Equal(10, options.Minutes);
        duration.SelectedItem = "24 giờ";
        Assert.Equal(1440, options.Minutes);
        duration.SelectedItem = "Không giới hạn";
        Assert.Equal(0, options.Minutes);
        return Task.CompletedTask;
    });
}
