using LanChat.Domain;
using LanChat.WinForms.Controls;

namespace LanChat.WinForms.Forms;

public sealed partial class MainForm
{
    private sealed class RemoteViewerDraft(string text)
    {
        internal string Text { get; set; } = text;
    }
    private readonly Dictionary<Guid, RemoteViewerDraft> _remoteViewerDrafts = [];
    private readonly LinkedList<Guid> _remoteViewerDraftRecency = new();

    private void ConfigureRemoteViewerChat(RemoteScreenViewer viewer, Guid conversation)
    {
        if (_activeConversation != conversation ||
            _summaries.FirstOrDefault(c => c.Id == conversation) is not { Kind: ConversationKind.Direct } peer) return;

        var initial = _remoteViewerDrafts.TryGetValue(conversation, out var previous) ? previous.Text : "";
        var draft = new RemoteViewerDraft(initial);
        _remoteViewerDrafts[conversation] = draft;
        _remoteViewerDraftRecency.Remove(conversation);
        _remoteViewerDraftRecency.AddLast(conversation);
        if (_remoteViewerDraftRecency.Count > 12)
        {
            _remoteViewerDrafts.Remove(_remoteViewerDraftRecency.First!.Value);
            _remoteViewerDraftRecency.RemoveFirst();
        }

        viewer.AttachChat(new RemoteViewerChatPanel(conversation, _localUser, peer.OtherUserId,
            new PersonName(peer.DisplayName, peer.Department).ToString(), initial, () => _store.Revision,
            ct => Task.Run(() => _store.GetMessagesAsync(conversation, ct: ct, limit: RemoteViewerChatPanel.RecentLimit), ct),
            text =>
            {
                if (IsDisposed || viewer.End.IsCancellationRequested || _activeConversation != conversation ||
                    !(_isSelectedNetwork?.Invoke() ?? true))
                    throw new InvalidOperationException("Hội thoại của phiên không còn mở.");

                // Reuse the regular composer all the way through local store and LAN replication.
                // SendSubmissionAsync captures the active conversation before its first await.
                return SendSubmissionAsync(new(text, [], null, null));
            },
            text =>
            {
                if (_remoteViewerDrafts.TryGetValue(conversation, out var current) && ReferenceEquals(current, draft))
                    draft.Text = text;
            }, viewer.End));
    }
}
