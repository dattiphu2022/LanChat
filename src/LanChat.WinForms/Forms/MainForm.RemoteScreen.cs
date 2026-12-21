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
    private RemoteInputViewer? _trackedDesktopViewer;
    private string? _desktopShareNotice;
    private bool _desktopShareCanResume;
    private Func<bool>? _hasStandaloneTrayDesktopStop;

    private void ConfigureRemoteScreen()
    {
        _remoteScreen = _services.GetService<IRemoteScreenService>();
        if (_remoteScreen is null) return;
        _chat.RemoteActionsRequested += ShowRemoteActions;
        _chat.DesktopShare.StopRequested += () => CaptureDesktopOwnerStop()?.Invoke();
        _chat.DesktopShare.ResumeRequested += () =>
        {
            if (_chat.DesktopShare.HasVisibleStop && _remoteScreenWindow is RemoteScreenPrompt { IsDesktop: true } prompt)
                prompt.RequestLocalDesktopResume();
        };
        // Standalone MainForm uses this tray icon; the multi-network workspace supplies its own menu.
        var trayMenu = new ThemeMenuStrip();
        Action? stopFromMenu = null;
        var trayStop = trayMenu.Items.Add("Dừng điều khiển", UiIcons.ForMenu(UiIcon.Stop), (_, _) => stopFromMenu?.Invoke());
        trayMenu.Opening += (_, e) =>
        {
            stopFromMenu = CaptureDesktopOwnerStop();
            e.Cancel = stopFromMenu is null;
        };
        _notification.ContextMenuStrip = trayMenu;
        _hasStandaloneTrayDesktopStop = () => _notification.Visible && !trayMenu.IsDisposed && trayMenu.Enabled &&
            ReferenceEquals(_notification.ContextMenuStrip, trayMenu) && trayMenu.Items.Contains(trayStop) && trayStop.Enabled && !trayStop.IsDisposed;
        Disposed += (_, _) => trayMenu.Dispose();
        ConfigureDesktopWorkflow();
        _remoteScreenListener = _remoteScreen.Listen(ConfirmRemoteScreenAsync, MayPresentRemoteOffer);
        Disposed += (_, _) => { CloseRemoteActions(); _remoteScreenListener?.Dispose(); _remoteScreenListener = null; _remoteScreenWindow?.CloseOnUi(); };
        VisibleChanged += (_, _) =>
        {
            if (Visible) { RefreshRemoteScreenCommand(); return; }
            CloseRemoteActions();
            UpdateDesktopShareSurface();
            if (KeepEstablishedDesktopSession()) return;
            ClearDesktopArm(true);
            _remoteScreenWindow?.StopOnUi();
        };
    }

    internal Action? CaptureDesktopOwnerStop()
    {
        if (_desktopArm?.Taken != true || _remoteScreenWindow is not RemoteScreenPrompt { IsDesktop: true } prompt ||
            prompt.End.IsCancellationRequested) return null;
        return BindDesktopStop<RemoteScreenWindow>(prompt, () => _remoteScreenWindow,
            window => !window.End.IsCancellationRequested, window => window.StopOnUi());
    }

    // A tray menu opened for an older share must not operate on a later one.
    internal static Action BindDesktopStop<T>(T session, Func<T?> current, Func<T, bool> running, Action<T> stop) where T : class =>
        () => { if (ReferenceEquals(current(), session) && running(session)) stop(session); };

    private bool CanShowDesktopChatStop() => !IsDisposed && !Disposing && Visible &&
        WindowState != FormWindowState.Minimized && (_isSelectedNetwork?.Invoke() ?? true) &&
        _screenConversation.HasValue && _screenConversation == _activeConversation;

    private bool HasDesktopTrayStop() =>
        (_hasWorkspaceTrayDesktopStop ?? _hasStandaloneTrayDesktopStop)?.Invoke() == true;

    private bool DesktopShareHasLostLocalStop() => MissingDesktopOwnerStop(
        _remoteScreenWindow is RemoteScreenPrompt { IsDesktop: true },
        CanShowDesktopChatStop() && _chat.DesktopShare.HasVisibleStop, HasDesktopTrayStop());

    private void UpdateDesktopShareSurface() => _chat.DesktopShare.Present(
        _remoteScreenWindow is RemoteScreenPrompt { IsDesktop: true } && CanShowDesktopChatStop() ? _desktopShareNotice : null,
        _desktopShareCanResume);

    internal static bool MissingDesktopOwnerStop(bool ownerShare, bool visibleChatStop, bool availableTrayStop) =>
        ownerShare && !visibleChatStop && !availableTrayStop;

    private ConversationSummary? ActivePrivateChat() =>
        _remoteScreen is not null && _activeConversation is Guid conversation && (_isSelectedNetwork?.Invoke() ?? true)
            ? _summaries.FirstOrDefault(item => item.Id == conversation && item.Kind == ConversationKind.Direct) : null;

    // Only an established, still attended session may leave its opening chat/tab.
    // Admission and a waiting/consumed-but-not-established approval remain view-bound.
    private bool KeepEstablishedDesktopSession()
    {
        var revoked = IsDisposed || Disposing || Volatile.Read(ref _desktopWindowsRevoked) != 0;
        return _remoteScreenWindow switch
        {
            RemoteScreenPrompt prompt => KeepEstablishedDesktopOwner(_desktopArm?.Taken == true,
                prompt.HasActiveDesktopShare, _desktopArm?.Conversation, _screenConversation, revoked, !DesktopShareHasLostLocalStop()),
            RemoteScreenViewer { IsDesktop: true } viewer => KeepEstablishedDesktopViewer(_trackedDesktopViewer?.Accepted == true,
                viewer.End.IsCancellationRequested || _trackedDesktopViewer?.Status == RemotePilotStatus.Ended, _screenConversation, revoked),
            _ => false
        };
    }

    internal static bool KeepEstablishedDesktopOwner(bool armTaken, bool activeShare, Guid? armConversation,
        Guid? sharedConversation, bool revoked, bool localStopAvailable) =>
        armTaken && activeShare && !revoked && localStopAvailable && armConversation.HasValue && armConversation == sharedConversation;

    internal static bool KeepEstablishedDesktopViewer(bool accepted, bool ended, Guid? sharedConversation, bool revoked) =>
        accepted && !ended && !revoked && sharedConversation.HasValue;

    private void RefreshRemoteScreenCommand()
    {
        var peer = ActivePrivateChat();
        UpdateDesktopShareSurface();
        var keepSession = KeepEstablishedDesktopSession();
        _chat.SetRemoteAvailable(peer is not null);
        if (_desktopArm is { } arm && StopDesktopArmForPresence(arm, peer?.Id, peer?.Presence == PresenceStatus.Online, keepSession))
            ClearDesktopArm(true);
        if (StopTrackedScreenForContext(_screenConversation, peer?.Id, keepSession)) _remoteScreenWindow?.StopOnUi();
        if (_desktopArm?.Conversation != peer?.Id) _chat.SetRemoteArmed(false, false);
        RefreshRemoteActionsState();
    }

    internal static bool StopDesktopArmForPresence(DesktopArm arm, Guid? current, bool online, bool keepEstablished = false) =>
        !keepEstablished && (arm.Conversation != current || (!arm.Taken && !online));

    internal static bool StopTrackedScreenForContext(Guid? trackedConversation, Guid? currentConversation, bool keepEstablished) =>
        !keepEstablished && trackedConversation.HasValue && trackedConversation != currentConversation;

    private bool TryTakeScreenUi() => !IsDisposed && IsHandleCreated && Visible &&
        (_isSelectedNetwork?.Invoke() ?? true) && Interlocked.CompareExchange(ref _remoteScreenUiSlot, 1, 0) == 0;

    private void TrackScreenWindow(RemoteScreenWindow window, Guid? conversation, RemoteInputViewer? desktopViewer = null)
    {
        _screenConversation = conversation;
        _remoteScreenWindow = window;
        _trackedDesktopViewer = desktopViewer;
        if (window is RemoteScreenPrompt { IsDesktop: true } prompt)
        {
            _desktopShareNotice = "Đang xác thực thiết bị…";
            _desktopShareCanResume = false;
            UpdateDesktopShareSurface();
            prompt.DesktopNoticeChanged += (notice, resume) =>
            {
                if (!ReferenceEquals(_remoteScreenWindow, prompt)) return;
                _desktopShareNotice = notice;
                _desktopShareCanResume = resume;
                UpdateDesktopShareSurface();
            };
        }
        window.FormClosed += (_, _) => ReleaseScreenWindow(window);
        window.Disposed += (_, _) => ReleaseScreenWindow(window);
    }

    private void ReleaseScreenWindow(RemoteScreenWindow window)
    {
        if (!ReferenceEquals(_remoteScreenWindow, window)) return;
        _remoteScreenWindow = null;
        _screenConversation = null;
        _trackedDesktopViewer = null;
        if (window is RemoteScreenPrompt { IsDesktop: true })
        {
            _desktopShareNotice = null;
            _desktopShareCanResume = false;
            UpdateDesktopShareSurface();
            ClearDesktopArm(false);
        }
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
                        if (!CanUseDesktopConsent(arm.Conversation) || !_chat.DesktopShare.HasVisibleStop)
                        { prompt.Dispose(); answer.TrySetResult(null); return; }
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
            TrackScreenWindow(viewer, conversation, desktop ? input : null);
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
