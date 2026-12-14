using LanChat.Application;
using LanChat.Domain;
using LanChat.WinForms.Controls;
using Microsoft.Extensions.DependencyInjection;

namespace LanChat.WinForms.Forms;

public sealed partial class MainForm
{
    private static int _remoteScreenUiSlot;
    private bool _inputPilotEnabled;
    private Guid? _screenConversation;
    private IRemoteScreenService? _remoteScreen;
    private IDisposable? _remoteScreenListener;
    private RemoteScreenWindow? _remoteScreenWindow;

    private void ConfigureRemoteScreen()
    {
        _remoteScreen = _services.GetService<IRemoteScreenService>();
        if (_remoteScreen is null) return;
        _chat.RemoteActionsRequested += ShowRemoteActions;
        ConfigureDesktopWorkflow();
        _remoteScreenListener = _remoteScreen.Listen(ConfirmRemoteScreenAsync, MayPresentRemoteOffer);
        Disposed += (_, _) => { CloseRemoteActions(); _remoteScreenListener?.Dispose(); _remoteScreenListener = null; _remoteScreenWindow?.CloseOnUi(); };
        VisibleChanged += (_, _) =>
        {
            if (Visible) return;
            CloseRemoteActions();
            if (KeepActiveDesktopShareInTray()) return;
            ClearDesktopArm(true);
            _remoteScreenWindow?.StopOnUi();
        };
    }

    private ConversationSummary? ActivePrivateChat() =>
        _remoteScreen is not null && _activeConversation is Guid conversation && (_isSelectedNetwork?.Invoke() ?? true)
            ? _summaries.FirstOrDefault(item => item.Id == conversation && item.Kind == ConversationKind.Direct) : null;

    // Used exclusively to maintain an already authorized share; admission and all other UI
    // operations continue to require the selected, visible workspace.
    private bool KeepActiveDesktopShareInTray() => KeepDesktopShareOnTrayHide(
        _isWorkspaceTraySessionSelected?.Invoke() == true,
        _desktopArm?.Taken == true,
        _remoteScreenWindow is RemoteScreenPrompt { HasActiveDesktopShare: true },
        _desktopArm?.Conversation, _screenConversation, _activeConversation,
        Volatile.Read(ref _desktopWindowsRevoked) != 0);

    internal static bool KeepDesktopShareOnTrayHide(bool traySelected, bool armTaken, bool activeShare,
        Guid? armConversation, Guid? sharedConversation, Guid? currentConversation, bool revoked) =>
        traySelected && armTaken && activeShare && !revoked && armConversation.HasValue &&
        armConversation == sharedConversation && armConversation == currentConversation;

    private ConversationSummary? ActiveRemoteSessionChat() => ActivePrivateChat() ??
        (KeepActiveDesktopShareInTray() && _activeConversation is Guid conversation
            ? _summaries.FirstOrDefault(item => item.Id == conversation && item.Kind == ConversationKind.Direct) : null);

    private void RefreshRemoteScreenCommand()
    {
        var peer = ActivePrivateChat();
        var sessionPeer = peer ?? ActiveRemoteSessionChat();
        var online = sessionPeer?.Presence == PresenceStatus.Online;
        _chat.SetRemoteAvailable(peer is not null);
        // Presence can legitimately be stale during a brief transport outage. A taken
        // request is governed by its authenticated session and the selected conversation.
        if (_desktopArm is { } arm && StopDesktopArmForPresence(arm, sessionPeer?.Id, online)) ClearDesktopArm(true);
        if (_screenConversation is { } active && active != sessionPeer?.Id) _remoteScreenWindow?.StopOnUi();
        RefreshRemoteActionsState();
    }

    internal static bool StopDesktopArmForPresence(DesktopArm arm, Guid? current, bool online) =>
        arm.Conversation != current || (!arm.Taken && !online);

    private bool TryTakeScreenUi() => !IsDisposed && IsHandleCreated && Visible &&
        (_isSelectedNetwork?.Invoke() ?? true) && Interlocked.CompareExchange(ref _remoteScreenUiSlot, 1, 0) == 0;

    private void TrackScreenWindow(RemoteScreenWindow window, Guid? conversation)
    {
        _screenConversation = conversation;
        _remoteScreenWindow = window;
        window.FormClosed += (_, _) => ReleaseScreenWindow(window);
        window.Disposed += (_, _) => ReleaseScreenWindow(window);
    }

    private void ReleaseScreenWindow(RemoteScreenWindow window)
    {
        if (!ReferenceEquals(_remoteScreenWindow, window)) return;
        _remoteScreenWindow = null;
        _screenConversation = null;
        if (window is RemoteScreenPrompt { IsDesktop: true }) ClearDesktopArm(false);
        Interlocked.Exchange(ref _remoteScreenUiSlot, 0);
    }

    private async Task<RemoteScreenApproval?> ConfirmRemoteScreenAsync(RemoteScreenOffer offer, CancellationToken token)
    {
        var answer = new TaskCompletionSource<RemoteScreenApproval?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = token.Register(() => answer.TrySetResult(null));
        try
        {
            BeginInvoke((Action)(async () =>
            {
                var arm = offer.Desktop ? MatchDesktopArm(offer) : null;
                if (token.IsCancellationRequested || (offer.Desktop && arm is null) || !TryTakeScreenUi())
                { answer.TrySetResult(null); return; }
                if (arm is not null && !arm.TryTake(offer, arm.Conversation))
                {
                    Interlocked.Exchange(ref _remoteScreenUiSlot, 0);
                    answer.TrySetResult(null);
                    return;
                }
                RemoteScreenPrompt? prompt = null;
                try
                {
                    prompt = new RemoteScreenPrompt(offer, _inputPilotEnabled, arm);
                    TrackScreenWindow(prompt, offer.Desktop ? offer.ConversationId : null);
                    using var closePrompt = token.Register(() =>
                    {
                        try { BeginInvoke((Action)(() => { if (!prompt.IsDisposed) prompt.Close(); })); }
                        catch (InvalidOperationException) { }
                    });
                    if (token.IsCancellationRequested) { prompt.Dispose(); return; }
                    CloseRemoteActions();
                    if (arm is not null)
                    {
                        if (!CanUseDesktopConsent(arm.Conversation)) { prompt.Dispose(); answer.TrySetResult(null); return; }
                        prompt.StartAuthorizedDesktop(offer, token);
                    }
                    else prompt.Show(UiInteraction.Owner(this));
                    var result = await prompt.Answer;
                    if (!answer.TrySetResult(result)) result?.Dispose();
                }
                catch
                {
                    if (prompt is null)
                    {
                        if (arm is not null) ClearDesktopArm(false);
                        Interlocked.Exchange(ref _remoteScreenUiSlot, 0);
                    }
                    else prompt.Dispose();
                    answer.TrySetResult(null);
                }
            }));
        }
        catch (InvalidOperationException) { return null; }
        return await answer.Task.ConfigureAwait(false);
    }

    private async Task ViewRemoteScreenAsync(bool usePilot, bool desktop = false, byte[]? password = null)
    {
        if (_remoteScreen is not { } service || ActivePrivateChat() is not { } peer) return;
        var conversation = peer.Id;
        if (!TryTakeScreenUi()) { UiInteraction.Warn(this, "LanChat đang có một yêu cầu hoặc phiên chia sẻ màn hình."); return; }
        RemoteScreenViewer? viewer = null;
        try
        {
            var input = desktop ? new RemoteInputViewer(desktop: true) :
                usePilot && _inputPilotEnabled ? new RemoteInputViewer() : null;
            viewer = new RemoteScreenViewer(peer.DisplayName, input);
            TrackScreenWindow(viewer, conversation);
            ConfigureRemoteViewerChat(viewer, conversation);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(viewer.End, _lifetime.Token);
            CloseRemoteActions();
            viewer.Show(UiInteraction.Owner(this));
            try
            {
                await Task.Run(() => desktop
                    ? service.ViewDesktopAsync(conversation, viewer.RenderAsync, input!, password, linked.Token)
                    : input is null ? service.ViewAsync(conversation, viewer.RenderAsync, linked.Token)
                    : service.ViewPilotAsync(conversation, viewer.RenderAsync, input, linked.Token), linked.Token);
            }
            catch (Exception) when (linked.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                viewer.Close();
                if (!IsDisposed)
                    UiInteraction.Warn(this, (desktop
                        ? input?.Accepted == true ? "Phiên điều khiển đã kết thúc. " :
                            "Chưa bắt đầu được phiên điều khiển. Kiểm tra mật khẩu, hai máy cùng LAN và người bên kia đã đồng ý. "
                        : "Phiên xem đã kết thúc hoặc không bắt đầu được. Kiểm tra hai máy cùng LAN, cùng phiên bản hỗ trợ và người bên kia đã đồng ý. ") +
                        UiText.HideIpAddresses(ex.Message));
            }
        }
        finally
        {
            if (viewer is null) Interlocked.Exchange(ref _remoteScreenUiSlot, 0);
            else { viewer.Dispose(); ReleaseScreenWindow(viewer); }
        }
    }
}
