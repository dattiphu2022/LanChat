using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using LanChat.Application;
using LanChat.Domain;
using LanChat.Infrastructure;
using LanChat.WinForms.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace LanChat.WinForms.Forms;

internal sealed record DesktopShareDisplay(string DeviceName, Rectangle Bounds)
{
    internal bool Matches(string deviceName, Rectangle bounds) =>
        Bounds == bounds && Bounds.Width > 0 && Bounds.Height > 0 &&
        string.Equals(DeviceName, deviceName, StringComparison.OrdinalIgnoreCase);

    internal Screen? Resolve() => Screen.AllScreens.FirstOrDefault(screen => Matches(screen.DeviceName, screen.Bounds));
}

internal sealed class DesktopArm(Guid conversation, RemoteDesktopPeer peer, int minutes,
    RemoteDesktopCredential? credential, DesktopShareDisplay display) : IDisposable
{
    private readonly long _armedAt = Stopwatch.GetTimestamp();
    private readonly bool _requiresPassword = credential is not null;
    internal Guid Conversation { get; } = conversation;
    internal RemoteDesktopPeer Peer { get; } = peer;
    internal int Minutes { get; } = minutes;
    internal DesktopShareDisplay Display { get; } = display;
    private RemoteDesktopCredential? _credential = credential;
    private int _disposed, _taken, _proofTaken;
    internal bool Taken => Volatile.Read(ref _taken) != 0;
    internal bool Expired => !Fresh(_armedAt, Stopwatch.GetTimestamp());
    internal static bool Fresh(long start, long now) => now >= start && now - start < 120 * Stopwatch.Frequency;
    internal bool Matches(RemoteScreenOffer offer, Guid? selectedChat) =>
        Volatile.Read(ref _disposed) == 0 && offer.Desktop && !Taken && !Expired && Conversation == selectedChat &&
        offer.ConversationId == Conversation && offer.ViewerNodeId == Peer.Node &&
        string.Equals(offer.DesktopBinding, Peer.Binding, StringComparison.Ordinal);

    internal bool TryTake(RemoteScreenOffer offer, Guid? selectedChat) =>
        Matches(offer, selectedChat) && Interlocked.CompareExchange(ref _taken, 1, 0) == 0;

    internal bool TryTakeVerifier(out (byte[]? Salt, byte[]? Verifier) proof)
    {
        proof = default;
        if (!Taken || Expired || Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _proofTaken, 1) != 0) return false;
        using var current = Interlocked.Exchange(ref _credential, null);
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (current is null) return !_requiresPassword;
        proof = (current.Salt, current.CopyVerifier());
        return true;
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        Interlocked.Exchange(ref _credential, null)?.Dispose();
    }
}

public sealed partial class MainForm
{
    private DesktopArm? _desktopArm;
    private bool _settingDesktopCheck, _openingDesktopOptions, _desktopPulse;
    private int _desktopWindowsRevoked;
    private readonly System.Windows.Forms.Timer _desktopArmedTimer = new() { Interval = 500 };
    private RemoteDesktopCredentialStore? _desktopCredentials;

    private void ConfigureDesktopWorkflow()
    {
        _desktopCredentials = new(_services.GetRequiredService<NodeOptions>().DataDirectory);
        _desktopArmedTimer.Tick += (_, _) =>
        {
            if (_desktopArm is not { } arm) return;
            var current = ActivePrivateChat();
            if (Volatile.Read(ref _desktopWindowsRevoked) != 0 || DesktopShareHasLostLocalStop() ||
                (!KeepEstablishedDesktopSession() &&
                    ((!arm.Taken && arm.Expired) || StopDesktopArmForPresence(arm, current?.Id, current?.Presence == PresenceStatus.Online))))
                ClearDesktopArm(true);
            else if (current?.Id == arm.Conversation) _chat.SetRemoteArmed(true, _desktopPulse = !_desktopPulse);
            else _chat.SetRemoteArmed(false, false);
        };
        SystemEvents.SessionSwitch += DesktopSessionChanged;
        SystemEvents.PowerModeChanged += DesktopPowerChanged;
        SystemEvents.DisplaySettingsChanged += DesktopDisplayChanged;
        NetworkChange.NetworkAddressChanged += DesktopNetworkChanged;
        Disposed += (_, _) =>
        {
            SystemEvents.SessionSwitch -= DesktopSessionChanged;
            SystemEvents.PowerModeChanged -= DesktopPowerChanged;
            SystemEvents.DisplaySettingsChanged -= DesktopDisplayChanged;
            NetworkChange.NetworkAddressChanged -= DesktopNetworkChanged;
            ClearDesktopArm(true);
            _desktopArmedTimer.Dispose();
        };
    }


    internal static string DesktopPrivilegeNotice(bool administrator) => administrator
        ? "LanChat đang chạy với quyền quản trị nên không thể bắt đầu phiên điều khiển từ xa. Phiên không cấp quyền quản trị cho máy đối diện. " +
          "Bạn có thể đề nghị Chỉ xem màn hình để hướng dẫn người tại máy thực hiện tác vụ cần quyền quản trị."
        : "LanChat chưa xác minh được quyền người dùng thường. Không thể cấp quyền điều khiển ở trạng thái này; " +
          "có thể sử dụng Chỉ xem màn hình nếu người ở máy chia sẻ đồng ý.";

    private bool CheckDesktopPrivileges()
    {
        // Check process privileges at each attempt; the explicit dialog presents the safety notice.
        if (!DesktopIntegrity.CanControl())
        {
            var administrator = false;
            try { administrator = Program.IsAdministrator(); }
            catch (System.Security.SecurityException) { }
            catch (UnauthorizedAccessException) { }
            UiInteraction.Warn(RemoteDialogContext, DesktopPrivilegeNotice(administrator));
            return false;
        }
        return true;
    }

    private async Task PrepareDesktopArmAsync()
    {
        if (_openingDesktopOptions || _remoteScreenWindow is not null || ActivePrivateChat() is not { Presence: PresenceStatus.Online } chat ||
            _remoteScreen is not { } service) return;
        _openingDesktopOptions = true;
        Interlocked.Exchange(ref _desktopWindowsRevoked, 0);
        var clickedDialog = _remoteActions;
        RemoteDesktopCredential? credential = null;
        byte[]? password = null;
        try
        {
            if (!CheckDesktopPrivileges()) return;
            var peer = await service.GetDesktopPeerAsync(chat.Id, _lifetime.Token);
            if (!CanArmFor(chat.Id) || !ReferenceEquals(_remoteActions, clickedDialog)) return;
            using var options = new RemoteDesktopOptions(chat.DisplayName, owner: true,
                hasSaved: _desktopCredentials!.Has(chat.Id), verifiedPeer: peer);
            if (UiInteraction.ShowDialog(options, RemoteDialogContext) != DialogResult.OK || !CanArmFor(chat.Id) || !ReferenceEquals(_remoteActions, clickedDialog)) return;
            var choice = options.Choice;
            var minutes = options.Minutes;
            if (choice == RemoteDesktopOptions.PasswordChoice.Delete)
            {
                _desktopCredentials.Delete(chat.Id);
                return;
            }
            if (options.Display is not { } display) return;
            if (choice is RemoteDesktopOptions.PasswordChoice.New or RemoteDesktopOptions.PasswordChoice.Remember)
            {
                password = options.TakePassword();
                if (password is null) return;
                credential = await Task.Run(() => RemoteDesktopCredential.Create(password), _lifetime.Token);
                if (!CanArmFor(chat.Id) || !ReferenceEquals(_remoteActions, clickedDialog)) return;
                if (choice == RemoteDesktopOptions.PasswordChoice.Remember)
                    _desktopCredentials.Save(chat.Id, peer, credential);
            }
            else if (choice == RemoteDesktopOptions.PasswordChoice.Saved)
            {
                try
                {
                    credential = _desktopCredentials.Load(chat.Id, peer);
                    if (credential is null) throw new IOException("Không còn mật khẩu đã lưu.");
                }
                catch (Exception ex) when (ex is IOException or CryptographicException)
                {
                    UiInteraction.Warn(this, "Không thể dùng mật khẩu đã lưu cho thiết bị này. Hãy đặt mật khẩu mới hoặc xóa mục đã lưu.");
                    return;
                }
            }
            if (!CanArmFor(chat.Id) || !ReferenceEquals(_remoteActions, clickedDialog) || display.Resolve() is null) return;
            ClearDesktopArm(false);
            Volatile.Write(ref _desktopArm, new DesktopArm(chat.Id, peer, minutes, credential, display));
            credential = null;
            SetDesktopCheckbox(true);
            _chat.SetRemoteArmed(true, true);
            RefreshRemoteActionsState();
            _desktopArmedTimer.Start();
        }
        finally
        {
            credential?.Dispose();
            if (password is not null) Array.Clear(password, 0, password.Length);
            _openingDesktopOptions = false;
        }
    }

    private bool CanArmFor(Guid chat) => _remoteScreenWindow is null && CanUseDesktopConsent(chat);

    private bool CanUseDesktopConsent(Guid chat) => !IsDisposed && !Disposing && IsHandleCreated &&
        Visible && WindowState != FormWindowState.Minimized &&
        Volatile.Read(ref _desktopWindowsRevoked) == 0 &&
        ActivePrivateChat() is { Presence: PresenceStatus.Online } active && active.Id == chat;

    private bool MayPresentRemoteOffer(RemoteScreenOffer offer)
    {
        if (!offer.Desktop) return true;
        // No WinForms reads on the connection thread. Recheck visibility, selected chat
        // and network on the UI thread before consuming the one-use local approval.
        var arm = Volatile.Read(ref _desktopArm);
        return Volatile.Read(ref _desktopWindowsRevoked) == 0 &&
            arm?.Matches(offer, arm.Conversation) == true;
    }

    private DesktopArm? MatchDesktopArm(RemoteScreenOffer offer)
    {
        var arm = _desktopArm;
        return arm is not null && CanArmFor(arm.Conversation) &&
            arm.Matches(offer, arm.Conversation) ? arm : null;
    }

    private async Task StartDesktopViewerAsync()
    {
        if (_openingDesktopOptions || _remoteScreenWindow is not null || ActivePrivateChat() is not { Presence: PresenceStatus.Online } chat) return;
        if (!CheckDesktopPrivileges()) return;
        _openingDesktopOptions = true;
        Interlocked.Exchange(ref _desktopWindowsRevoked, 0);
        byte[]? password = null;
        try
        {
            using var options = new RemoteDesktopOptions(chat.DisplayName, owner: false);
            if (UiInteraction.ShowDialog(options, RemoteDialogContext) != DialogResult.OK || !CanArmFor(chat.Id)) return;
            password = options.TakePassword();
        }
        finally { _openingDesktopOptions = false; }
        try
        {
            ClearDesktopArm(true);
            await ViewRemoteScreenAsync(true, desktop: true, password);
        }
        finally { if (password is not null) Array.Clear(password, 0, password.Length); }
    }

    private void SetDesktopCheckbox(bool value)
    {
        if (_remoteActions is not { IsDisposed: false } dialog) return;
        _settingDesktopCheck = true;
        try { dialog.AllowRemote.Checked = value; }
        finally { _settingDesktopCheck = false; }
    }

    private void ClearDesktopArm(bool stop)
    {
        Interlocked.Exchange(ref _desktopArm, null)?.Dispose();
        _desktopArmedTimer.Stop();
        if (!IsDisposed)
        {
            SetDesktopCheckbox(false);
            _chat.SetRemoteArmed(false, false);
            RefreshRemoteActionsState();
        }
        if (stop && _remoteScreenWindow is RemoteScreenPrompt { IsDesktop: true } prompt) prompt.StopOnUi();
    }

    private void DesktopSessionChanged(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.RemoteDisconnect
            or SessionSwitchReason.SessionLogoff or SessionSwitchReason.SessionUnlock) RevokeDesktopFromWindows();
    }

    private void DesktopPowerChanged(object? sender, PowerModeChangedEventArgs e)
    { if (e.Mode == PowerModes.Suspend) RevokeDesktopFromWindows(); }
    private void DesktopDisplayChanged(object? sender, EventArgs e) => RevokeDesktopFromWindows();
    private void DesktopNetworkChanged(object? sender, EventArgs e)
    {
        // Do not treat a Windows address-change notification alone as permission to
        // end or resume a current session. Its authenticated direct route is rechecked by the transport.
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() =>
        {
            if (_desktopArm is { Taken: false } && _remoteScreenWindow is not { IsDesktop: true }) ClearDesktopArm(true);
        })); }
        catch (InvalidOperationException) { }
    }

    private void RevokeDesktopFromWindows()
    {
        Interlocked.Exchange(ref _desktopWindowsRevoked, 1);
        if (_remoteScreenWindow is { IsDesktop: true } window) window.StopOnUi();
        try { if (IsHandleCreated && !IsDisposed) BeginInvoke((Action)(() => ClearDesktopArm(true))); }
        catch (InvalidOperationException) { }
    }
}
