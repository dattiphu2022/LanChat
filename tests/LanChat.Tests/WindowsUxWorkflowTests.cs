using System.Drawing;
using System.Windows.Forms;
using LanChat.Application;
using LanChat.Domain;
using LanChat.Infrastructure;
using LanChat.WinForms.Controls;
using LanChat.WinForms.Forms;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LanChat.Tests;

public sealed partial class WindowsUiTests
{
    [Fact]
    public Task ExpandingHistorySearchRunsTheCurrentQuery() => OnUi(async host =>
    {
        var requested = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var panel = new ConversationPanel { Visible = true };
        host.Controls.Add(panel);
        panel.FocusSearch();
        Children(panel).OfType<PromptTextBox>().Single(input => input.AccessibleName == "Tìm tin nhắn trong hội thoại").Text = "  tro ly ";
        string? query = null;
        panel.GlobalSearchRequested += value => query = value;
        Button(panel, "Tìm trong toàn bộ lịch sử…").PerformClick();
        Assert.Equal("tro ly", query);
        using var search = new MessageSearchForm((text, _) =>
        {
            requested.TrySetResult(text);
            return Task.FromResult(Array.Empty<SearchResult>());
        }, [], query!);
        search.Show(host);
        Assert.Equal("tro ly", await requested.Task);
        await Until(() => Children(search).OfType<Label>().Any(label => label.Text == "Không tìm thấy tin nhắn."));
    });

    [Fact]
    public Task TransferShortcutFindsFilteredFileAndRetainsUnavailableSourceFeedback() => OnUi(async host =>
    {
        using var actions = new AttachmentActions(new HeldPreparation());
        var file = new AttachmentDto(Guid.NewGuid(), Guid.NewGuid(), "Báo cáo.docx", "application/octet-stream", 2048, new string('a', 64));
        var entry = new TransferEntry(file, "Nhóm kiểm thử", Guid.NewGuid());
        TransferEntry? requested = null;
        using var center = new TransferCenterForm(actions, CancellationToken.None, _ => Task.FromResult(new[] { entry }),
            openMessage: item => { requested = item; return Task.FromResult(false); });
        center.Show(host);
        var grid = Children(center).OfType<DataGridView>().Single();
        await Until(() => grid.Rows.Count == 1);
        var filter = Children(center).OfType<PromptTextBox>().Single();
        filter.Text = "Tên khác";
        Assert.False(grid.Rows[0].Visible);
        await center.SelectAttachmentAsync(file.Id);
        Assert.Equal("", filter.Text);
        Assert.Same(grid.Rows[0], grid.CurrentRow);
        Button(center, "Về tin nhắn gốc").PerformClick();
        Assert.Equal(entry, requested);
        Assert.Contains(Children(center).OfType<Label>(), label => label.Text.Contains("đã bị thu hồi"));
        Assert.True(center.Visible);
    });


    [Fact]
    public Task ScreenViewCommandAppearsOnlyForPrivateChat() => OnUi(async host =>
    {
        var cluster = Guid.NewGuid(); var secret = FrameworkIO.RandomBytes(32);
        await using var node = new TestNode(cluster, secret);
        await using var peer = new TestNode(cluster, secret);
        await node.InitializeAsync();
        await peer.InitializeAsync();
        var b = await peer.Store.GetNodeInfoAsync();
        await node.Store.RememberPeerAsync(b, "127.0.0.1");
        var id = await node.Store.OpenDirectAsync(b.User.Id);
        using var view = ActivatorUtilities.CreateInstance<MainForm>(node.Host.Services, new EmptyScanner(),
            new ChatImageService(node.Host.Services.GetRequiredService<IFileTransferService>()));
        view.EmbedInWorkspace((_, _, _, _) => { }, () => true);
        host.Controls.Add(view); view.Show(); await view.StartViewAsync();
        var chat = Children(view).OfType<ChatViewControl>().Single();
        var command = Children(chat).OfType<Button>().Single(button => button.AccessibleName == "Điều khiển từ xa");
        var shared = Children(chat).OfType<Button>().Single(button => button.AccessibleName == "Các thư mục luôn được chia sẻ");
        var connection = Field<ToolStripDropDownButton>(view, "_connectionActions");
        Assert.DoesNotContain(connection.DropDownItems.Cast<ToolStripItem>(), item =>
            item.Text.Contains("điều khiển") || item.Text.Contains("chuột/phím"));
        Assert.False(command.Visible);
        Assert.False(shared.Visible);
        await view.SelectConversationAsync(id);
        Assert.True(command.Visible && shared.Visible);
        Assert.Empty(host.OwnedForms.OfType<ChatToolDialog>());
        command.PerformClick();
        var remote = Assert.Single(host.OwnedForms.OfType<RemoteActionsDialog>());
        Assert.Equal(id, remote.Conversation);
        Assert.True(remote.ViewRemote.Visible && remote.AllowRemote.Visible);
        Assert.False(remote.AllowRemote.Checked);
        Assert.True(view.Enabled);
        Assert.Null(UiInteraction.ForegroundDialog(host));
        command.PerformClick();
        Assert.Same(remote, Assert.Single(host.OwnedForms.OfType<RemoteActionsDialog>()));
        shared.PerformClick();
        Assert.True(remote.IsDisposed);
        var folders = Assert.Single(host.OwnedForms.OfType<SharedFoldersDialog>());
        Assert.Equal(id, folders.Conversation);
        Assert.True(folders.Visible);
        Assert.True(view.Enabled);
        Assert.Null(UiInteraction.ForegroundDialog(host));
        // An arbitrary id is not an established direct conversation.
        await view.SelectConversationAsync(Guid.NewGuid());
        Assert.True(folders.IsDisposed);
        Assert.False(command.Visible);
        Assert.False(shared.Visible);
    });

    [Fact]
    public Task CurrentNetworkScanUsesTheSameActionFromConnectionAndDetails() => OnUi(async host =>
    {
        await using var left = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await using var right = new TestNode(Guid.NewGuid(), FrameworkIO.RandomBytes(32));
        await left.InitializeAsync();
        await right.InitializeAsync();
        var leftScan = new EmptyScanner();
        var rightScan = new EmptyScanner();
        MainForm CreateView(TestNode node, ILanScanner scanner)
        {
            var view = ActivatorUtilities.CreateInstance<MainForm>(node.Host.Services, scanner,
                new ChatImageService(node.Host.Services.GetRequiredService<IFileTransferService>()));
            view.EmbedInWorkspace((_, _, _, _) => { }, () => true);
            return view;
        }
        using var tabs = new TabControl { Dock = DockStyle.Fill };
        using var first = CreateView(left, leftScan);
        using var second = CreateView(right, rightScan);
        foreach (var view in new[] { first, second })
        {
            var page = new TabPage();
            tabs.TabPages.Add(page);
            view.Dock = DockStyle.Fill;
            page.Controls.Add(view);
            view.Show();
        }
        host.Controls.Add(tabs);
        await first.StartViewAsync();
        var strip = Children(first).OfType<StatusStrip>().Single();
        var actions = strip.Items.OfType<ToolStripDropDownButton>().Single();
        var diagnostics = strip.Items.OfType<ToolStripButton>().Single(button => button.Text == "Xem chẩn đoán");
        Assert.False(diagnostics.Available);
        actions.DropDownItems.Cast<ToolStripItem>().Single(item => item.Text == "Quét mạng hiện tại").PerformClick();
        await Until(() => diagnostics.Available);
        Assert.Equal(1, leftScan.Count);
        Assert.Equal(0, rightScan.Count);

        var driver = Signal();
        host.BeginInvoke((Action)(async () =>
        {
            NetworkForm? details = null;
            try
            {
                await Until(() => (details = System.Windows.Forms.Application.OpenForms.OfType<NetworkForm>().FirstOrDefault()) is not null);
                Assert.True(Button(details!, "Xem chẩn đoán").Visible);
                Button(details!, "Quét mạng hiện tại").PerformClick();
                await Until(() => leftScan.Count == 2 && Button(details!, "Xem chẩn đoán").Visible);
                Assert.Equal(0, rightScan.Count);
                driver.TrySetResult(true);
            }
            catch (Exception ex) { driver.TrySetException(ex); }
            finally { details?.Close(); }
        }));
        actions.DropDownItems.Cast<ToolStripItem>().Single(item => item.Text == "Kiểm tra mạng…").PerformClick();
        await driver.Task;
    });

    private sealed class EmptyScanner : ILanScanner
    {
        public int Count { get; private set; }
        public Task<IReadOnlyList<DiscoveredPeerDto>> ScanAsync(CancellationToken cancellationToken,
            IProgress<LanScanProgress>? progress)
        {
            Count++;
            return Task.FromResult<IReadOnlyList<DiscoveredPeerDto>>([]);
        }
    }

    [Fact]
    public Task MemberSearchPreservesHiddenUnsavedEdits() => OnUi(host =>
    {
        using var members = new GroupMembersControl(true); host.Controls.Add(members);
        var own=Guid.NewGuid(); var a=Guid.NewGuid(); var b=Guid.NewGuid();
        UserSummary Person(Guid id,string name)=>new(id,name,"Đơn vị","Máy","127.0.0.1",1,Guid.NewGuid(),0,PresenceStatus.Offline);
        var contacts=new Dictionary<Guid,UserSummary> { [a]=Person(a,"Nguyễn An"), [b]=Person(b,"Trần Bình") };
        var group=new GroupSummary(Guid.NewGuid(),"Nhóm thử",own,[own,a],false,null);
        members.Bind(group,contacts,own,new PersonName("Chủ nhóm")); members.SetActions(true,true);
        var search=Children(members).OfType<PromptTextBox>().Single(); search.Text="Binh";
        Assert.Single(members.List.Items.Cast<object>()); members.List.SetItemChecked(0,true);
        search.Text="Nguyen An"; members.List.SetItemChecked(members.List.Items.Cast<SelectionItem>().ToList().FindIndex(item=>item.Id==a),false); search.Clear();
        GroupMemberChanges? changes=null; members.SaveRequested+=value=>changes=value;
        Button(members,"Lưu thành viên").PerformClick(); Assert.NotNull(changes);
        Assert.Contains(changes!.Edits,e=>e.Key==b&&e.Value); Assert.Contains(changes.Edits,e=>e.Key==a&&!e.Value);
        Assert.Contains(Children(members).OfType<Label>(),l=>l.Text.Contains("2 thay đổi chưa lưu"));
        var output=Environment.GetEnvironmentVariable("LANCHAT_UI_CAPTURE_DIR");
        if(!string.IsNullOrEmpty(output)) { Directory.CreateDirectory(output); using var bitmap=new Bitmap(members.Width,members.Height); members.DrawToBitmap(bitmap,new Rectangle(Point.Empty,members.Size)); bitmap.Save(Path.Combine(output,"group-members.png")); }
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(96)] [InlineData(120)] [InlineData(144)] [InlineData(192)]
    public Task QrPreviewCopiesExactUtf8TextAndKeepsButtonsAccessible(int dpi) => OnUi(async host =>
    {
        var original="Nguyên văn tiếng Việt\n\nDòng tiếp theo 👋";
        var copied = new List<string>();
        using var form = new QrShareForm(QrText.From([new LanChat.Domain.Message { Id=Guid.NewGuid(),Text=original,CreatedAtTicks=DateTime.UtcNow.Ticks }]),
            (_, text) => { copied.Add(text); return true; });
        form.Show(host); using var fonts=SimulateDpi(form,dpi); form.ClientSize=new Size(540*dpi/96,480*dpi/96); await Task.Delay(30);
        Button(form,"Sao chép văn bản").PerformClick();
        Assert.Contains(Children(form).OfType<Label>(),label=>label.Text.Contains("Đã sao chép nguyên văn"));
        Assert.Equal(original, Assert.Single(copied));
        foreach(var button in Children(form).OfType<Button>().Where(b=>b.Visible))
        {
            var bounds=button.RectangleToScreen(button.ClientRectangle); var visible=bounds;
            for(var parent=button.Parent;parent is not null;parent=parent.Parent) visible=Rectangle.Intersect(visible,parent.RectangleToScreen(parent.ClientRectangle));
            Assert.Equal(bounds,visible);
        }
        var output=Environment.GetEnvironmentVariable("LANCHAT_UI_CAPTURE_DIR");
        if(!string.IsNullOrEmpty(output)) { Directory.CreateDirectory(output); using var bitmap=new Bitmap(form.Width,form.Height); form.DrawToBitmap(bitmap,new Rectangle(Point.Empty,form.Size)); bitmap.Save(Path.Combine(output,$"qr-{dpi}.png")); }
    });

    [Fact]
    public Task ClosingTransferCenterDoesNotCancelNetworkPreparationOrDuplicateWindowWork() => OnUi(async host =>
    {
        using var network=new CancellationTokenSource(); var files=new HeldPreparation(); using var actions=new AttachmentActions(files);
        var file=new AttachmentDto(Guid.NewGuid(),Guid.NewGuid(),"Báo cáo.docx","application/octet-stream",2048,new string('a',64));
        using var center=new TransferCenterForm(actions,network.Token,_=>Task.FromResult(new[] {new TransferEntry(file,"Nhóm kiểm thử",Guid.NewGuid())}));
        center.Show(host); await Until(()=>Children(center).OfType<DataGridView>().Single().Rows.Count==1);
        var grid=Children(center).OfType<DataGridView>().Single(); grid.CurrentCell=grid.Rows[0].Cells[0];
        Button(center,"Chuẩn bị / Thử lại").PerformClick(); await files.Started.Task;
        Assert.True(actions.IsBusy(file.Id));
        var output=Environment.GetEnvironmentVariable("LANCHAT_UI_CAPTURE_DIR");
        if(!string.IsNullOrEmpty(output)) { Directory.CreateDirectory(output); using var bitmap=new Bitmap(center.Width,center.Height); center.DrawToBitmap(bitmap,new Rectangle(Point.Empty,center.Size)); bitmap.Save(Path.Combine(output,"transfer-center.png")); }
        center.Close(); Assert.True(center.IsDisposed);
        Assert.False(files.Token.IsCancellationRequested); Assert.True(actions.HasActiveOperations);
        files.Finish.SetResult(true); await Until(()=>!actions.IsBusy(file.Id)); Assert.False(network.IsCancellationRequested);
    });

    [Fact]
    public Task ResourceSavingDefersAutomaticImageThumbnailsUntilDisabled() => OnUi(async host =>
    {
        var files = new HeldPreparation();
        var file = new AttachmentDto(Guid.NewGuid(), Guid.NewGuid(), "Ảnh.gif", "image/gif", 2048, new string('a', 64));
        using var thumbnail = new ImageThumbnailControl(file, new ChatImageService(files));
        thumbnail.SetResourceSaving(true);
        host.Controls.Add(thumbnail);
        thumbnail.EnsureLoaded();
        Assert.False(files.DownloadStarted);
        Assert.Contains(Children(thumbnail).OfType<Label>(), label => label.Text == "Bấm để xem ảnh");
        thumbnail.SetResourceSaving(false);
        await Until(() => files.DownloadStarted);
    });

    private sealed class HeldPreparation : IFileTransferService
    {
        internal TaskCompletionSource<bool> Started {get;}=Signal(); internal TaskCompletionSource<bool> Finish {get;}=Signal();
        internal CancellationToken Token;
        internal bool DownloadStarted { get; private set; }
        public FileProgress? GetPreparationState(Guid id)=>Started.Task.IsCompleted&&!Finish.Task.IsCompleted?new(10,100,AttachmentPhase.Downloading):null;
        public async Task<string> PrepareOpenAsync(AttachmentDto file,IProgress<FileProgress>? progress=null,CancellationToken ct=default)
        { Token=ct; Started.TrySetResult(true); progress?.Report(new(10,100)); await Wait(Finish.Task,ct); return "prepared"; }
        public Task<LocalAttachmentLocation> GetLocalLocationAsync(AttachmentDto file,CancellationToken ct=default)=>Task.FromResult(new LocalAttachmentLocation("prepared",false,Finish.Task.IsCompleted));
        public Task<AttachmentDto> ImportLocalAsync(string path,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<AttachmentDto> ImportFolderAsync(string path,IProgress<string>? progress=null,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<string?> GetLocalPathAsync(string sha256,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<string> DownloadAsync(AttachmentDto file,IProgress<FileProgress>? progress=null,CancellationToken ct=default)
        { DownloadStarted = true; throw new NotSupportedException(); }
        public Task<string> SaveLocalAsync(AttachmentDto file,string destination,bool overwrite=false,IProgress<FileProgress>? progress=null,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task RelinkLocalAsync(AttachmentDto file,string path,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<string> RestoreLocalAsync(AttachmentDto file,IProgress<FileProgress>? progress=null,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<AttachmentDto[]> PrepareForwardCopiesAsync(AttachmentDto file,int copies,IProgress<FileProgress>? progress=null,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<AttachmentDto> PrepareForwardAsync(AttachmentDto file,IProgress<FileProgress>? progress=null,CancellationToken ct=default)=>throw new NotSupportedException();
    }
}
