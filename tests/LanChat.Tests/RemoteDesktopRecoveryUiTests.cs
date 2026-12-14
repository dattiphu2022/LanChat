using System.Drawing;
using System.Net.Sockets;
using System.Windows.Forms;
using LanChat.Application;
using LanChat.Infrastructure;
using LanChat.WinForms.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed partial class WindowsUiTests
{
    [Fact]
    public Task DesktopRecoveryPaintsFreshStaticFrameInActualViewer() => OnUi(async host =>
    {
        var cluster = Guid.NewGuid();
        var secret = FrameworkIO.RandomBytes(32);
        await using var sharing = new TestNode(cluster, secret, "Máy chia sẻ mô phỏng");
        await using var helping = new TestNode(cluster, secret, "Máy xem mô phỏng");
        await sharing.InitializeAsync();
        await helping.InitializeAsync();
        var serving = sharing.Host.Services.GetRequiredService<RemoteScreenService>();
        serving.AllowLoopbackForTests = true;
        var viewing = helping.Host.Services.GetRequiredService<RemoteScreenService>();
        viewing.AllowLoopbackForTests = true;
        var sharePeer = await sharing.Store.GetNodeInfoAsync();
        var helpPeer = await helping.Store.GetNodeInfoAsync();
        await sharing.Store.RememberPeerAsync(helpPeer, "127.0.0.1");
        await helping.Store.RememberPeerAsync(sharePeer, "127.0.0.1");
        var chat = await sharing.Store.OpenDirectAsync(helpPeer.User.Id);
        Assert.Equal(chat, await helping.Store.OpenDirectAsync(sharePeer.User.Id));
        await sharing.Host.StartAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = new CancellationTokenSource();
        using var fakeInput = new SyntheticInputTarget();
        var opens = 0;
        TcpClient? original = null;
        serving.DesktopAcceptedSocketForTests = socket => Interlocked.Exchange(ref original, socket);
        using var listen = serving.Listen((_, _) => Task.FromResult<RemoteScreenApproval?>(new RemoteScreenApproval(
            4, 4, () => new StaticRecoveryImage(Interlocked.Increment(ref opens) == 1 ? (byte)43 : (byte)202), stop.Token, () => { })
        {
            DesktopMinutes = 0,
            OpenDesktop = () => fakeInput
        }));

        var input = new RemoteInputViewer(desktop: true);
        using var viewer = new RemoteScreenViewer("Máy chia sẻ mô phỏng", input) { Opacity = 0 };
        viewer.Show(host);
        var picture = Children(viewer).OfType<PictureBox>().Single();
        var acknowledged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        serving.DesktopChannelForTests = _ => acknowledged.TrySetResult(true);
        var running = viewing.ViewDesktopAsync(chat, viewer.RenderAsync, input, null, timeout.Token);
        async Task AwaitPixel(byte blue)
        {
            while (picture.Image is not Bitmap bitmap || bitmap.GetPixel(0, 0).B != blue)
            {
                await Task.Delay(40, timeout.Token);
                if (running.IsCompleted) throw new InvalidOperationException("Phiên đã ngắt trước khi hiển thị ảnh đã xác thực.", running.Exception);
            }
        }

        try
        {
            await AwaitPixel(43);
            // Wait until the first frame has been acknowledged, not just queued to paint.
            Assert.Same(acknowledged.Task, await Task.WhenAny(acknowledged.Task, Task.Delay(5000, timeout.Token)));
            var socket = Volatile.Read(ref original);
            Assert.NotNull(socket);
            socket!.Close();
            await AwaitPixel(202);
            Assert.Equal(RemotePilotStatus.Granted, input.Status);
            Assert.Equal(2, Volatile.Read(ref opens));
            Assert.Empty(fakeInput.Events);
        }
        finally
        {
            timeout.Cancel();
            stop.Cancel();
            _ = await Record.ExceptionAsync(() => running);
        }
    });

    private sealed class StaticRecoveryImage(byte marker) : IRemoteScreenSource
    {
        public void Capture(byte[] target) => target[0] = marker;
        public void Dispose() { }
    }
}
