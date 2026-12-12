#:project ../src/HMoeViewer/HMoeViewer.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false

using HMoeData.Models;
using HMoeViewer.Core;
using HMoeViewer.Downloads;
using HMoeViewer.Extraction;
using Post = HMoeData.Models.Post;
using ArticlePost = HMoeViewer.Extraction.Post;

static void Check(bool success, string scenario)
{
    Console.WriteLine($"{(success ? "PASS" : "FAIL")} {scenario}");
    if (!success)
        Environment.ExitCode = 1;
}

{
    var store = new TestStore();
    var model = await store.OpenAsync();
    var item = model.DisplayedItems.Single();
    var append = new TaskCompletionSource();
    store.Appending = append.Task;
    store.OnRead = () => _ = model.MarkViewedAsync(item);
    model.DatabasePath = "next.db";
    var reload = model.LoadAsync();
    item.IsSelected = false;
    append.SetResult();
    await reload;
    Check(store.Saved is { State: PostSelectionState.Unselected } && model.CurrentBatch?.DatabasePath == Path.GetFullPath("next.db"),
        "Edit while reload waits for history is saved to the old batch");
}

{
    var store = new TestStore { Appending = Task.FromException(new IOException("disk full")) };
    var model = await store.OpenAsync();
    model.DisplayedItems.Single().IsSelected = false;
    model.DatabasePath = "next.db";
    await model.LoadAsync();
    Check(store.Saved is null && model.HasChanges && model.CurrentBatch?.DatabasePath == Path.GetFullPath("test.db"),
        "Failed history write blocks both the selection write and batch replacement");
    store.Appending = Task.CompletedTask;
    Check(await model.SaveAsync() && !model.HasChanges && store.History.Count is 1 && store.Saved is { State: PostSelectionState.Unselected },
        "Retry persists the pending edit once");
}

{
    var store = new TestStore();
    var model = await store.OpenAsync();
    var item = model.DisplayedItems.Single();
    var review = new ArticleReviewViewModel(model, item);
    var loading = review.LoadAsync();
    review.Dispose();
    store.Article.SetResult(new("body", "images"));
    await loading;
    Check(!item.IsViewed && !review.IsLoaded && !review.IsBusy && store.History.Count is 0,
        "Late article result does not mark a closed review as viewed");
}

foreach (var reload in new[] { false, true })
{
    var store = new TestStore();
    var model = await store.OpenAsync();
    model.BrowseMode = BrowseMode.Download;
    var sending = model.SendAllToClientAsync();
    if (reload)
        await model.LoadAsync();
    else
        model.Remove(model.DisplayedItems.Single());
    store.Queue.SetResult();
    await sending;
    Check(store.Sent.Count is 0 && !model.IsSendingToClient, reload
        ? "Refresh invalidates the queued send even for the same batch"
        : "Removed item is not sent when the queue drains");
}

{
    var store = new TestStore();
    var model = await store.OpenAsync();
    model.BrowseMode = BrowseMode.Download;
    var item = model.DisplayedItems.Single();
    store.Queue.SetResult();
    await model.SendAllToClientAsync();
    await model.SendAllToClientAsync();
    Check(item.IsDownloaded && store.Sent.Count is 2 && store.Sent.Distinct().Count() is 2,
        "Bulk sends each unique link once and skips recorded submissions");
    await model.SendToClientAsync(item.DownloadLinks[0], item);
    Check(store.Sent.Count is 3 && store.History.Count is 1,
        "Explicit resend is allowed without duplicating progress history");
}

{
    var reply = new TaskCompletionSource();
    var store = new TestStore { Reply = reply.Task };
    var model = await store.OpenAsync();
    var item = model.DisplayedItems.Single();
    var sending = model.SendToClientAsync(item.DownloadLinks[0], item);
    model.DatabasePath = "next.db";
    await model.LoadAsync();
    var status = model.Status;
    reply.SetResult();
    await sending;
    Check(model.Status == status && !model.IsSendingToClient && store.History.Count is 0,
        "Late client receipt does not change the new batch");
}

{
    var store = new TestStore();
    var model = await store.OpenAsync();
    var item = model.DisplayedItems.Single();
    _ = await model.MarkViewedAsync(item);
    _ = await model.MarkDownloadedAsync(item);
    var first = model.UndoHistory.Last();
    first.ReplayCommand.Execute(null);
    Check(item.IsViewed && item.IsDownloaded && store.History.Count is 2 && model.RedoHistory.Count is 0,
        "Out-of-order replay checks all temporary flags before writing");
    model.UndoCommand.Execute(null);
    first.ReplayCommand.Execute(null);
    var reopened = await store.OpenAsync();
    reopened.RedoCommand.Execute(null);
    Check(reopened.DisplayedItems.Single().ReviewStage is TemporaryReviewStage.Viewed
        && reopened.UndoHistory.Count is 1 && reopened.RedoHistory.Count is 1,
        "Replay order survives reopening the batch");
    var stale = reopened.RedoHistory.Single();
    _ = await reopened.MarkDetailAcceptedAsync(reopened.DisplayedItems.Single());
    stale.ReplayCommand.Execute(null);
    Check(reopened.RedoHistory.Count is 0 && !reopened.DisplayedItems.Single().IsDownloaded,
        "New edit invalidates old redo commands");
}

{
    var store = new TestStore();
    var model = await store.OpenAsync();
    var item = model.DisplayedItems.Single();
    _ = await model.MarkViewedAsync(item);
    _ = await model.MarkDetailAcceptedAsync(item);
    item.IsSelected = false;
    item.IsSelected = true;
    Check(item.IsPendingDetailReview && item.IsViewed, "Reselect clears acceptance but preserves progress");
    model.UndoCommand.Execute(null);
    Check(!item.IsSelected && item.ReviewStage == (TemporaryReviewStage.Viewed | TemporaryReviewStage.DetailAccepted),
        "One undo restores both selection and temporary flags");
}

sealed class TestStore : IPostRepository, ISelectionHistoryStore, IArticleReviewService, IClientDownloadService
{
    public Task Appending { get; set; } = Task.CompletedTask;

    public Action? OnRead { get; set; }

    public PostSelection? Saved { get; private set; }

    public List<SelectionChange> History { get; } = [];

    public TaskCompletionSource<CachedArticle> Article { get; } = new();

    public TaskCompletionSource Queue { get; } = new();

    public List<ClientDownloadRequest> Sent { get; } = [];

    public Task Reply { get; init; } = Task.CompletedTask;

    public async Task<MainViewModel> OpenAsync()
    {
        var model = new MainViewModel(this, this, this) { DatabasePath = "test.db", ClientDownloads = this, AutoSave = false };
        await model.LoadAsync();
        return model;
    }

    public Task<IReadOnlyList<Post>> LoadLatestAsync(string databasePath)
    {
        var url = new Uri("https://example.invalid/");
        return Task.FromResult<IReadOnlyList<Post>>([new()
        {
            Id = 1, Title = "Test", Url = url, Slug = "", CommentsCount = 0, Type = "", IsSelected = PostSelectionState.Selected,
            Thumbnail = new() { Id = "", Width = "", Height = "", Url = url, Visible = false },
            Author = new()
            {
                Id = 1, Uid = "", Name = "", Url = url, AvatarUrl = url, Des = "", CommentsCount = 0, PostsCount = 0,
                Point = 0, Medals = [], FollowersCount = 0, FansCount = 0, Role = new() { Color = "", Name = "" }
            },
            Cats = [], Tags = [], Excerpt = "", Content = "", Date = default, ModifiedDate = default, Views = 0
        }]);
    }

    public Task SaveAsync(string databasePath, IReadOnlyList<PostSelection> selections)
    {
        if (databasePath == Path.GetFullPath("test.db"))
            Saved = selections.Single();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SelectionChange>> ReadAsync(SelectionBatch batch, CancellationToken token)
    {
        OnRead?.Invoke();
        return Task.FromResult<IReadOnlyList<SelectionChange>>([.. History]);
    }

    public async Task AppendAsync(SelectionBatch batch, IReadOnlyList<SelectionChange> changes, CancellationToken token)
    {
        await Appending;
        History.AddRange(changes);
    }

    public event Action<SelectionBatch, int>? BodyCached { add { } remove { } }

    public bool IsBodyCached(SelectionBatch batch, int postId) => false;

    public void QueueCache(SelectionBatch batch, ArticlePost post) { }

    public Task<CachedArticle> GetArticleAsync(SelectionBatch batch, ArticlePost post, CancellationToken token) => Article.Task;

    public Task WaitForQueuedCacheAsync(CancellationToken token) => Queue.Task;

    public Task<PostResult?> ReadAcceptanceAsync(SelectionBatch batch, int postId, CancellationToken token)
    {
        var link = new Link("https://pan.baidu.com/s/test", null, null, []);
        return Task.FromResult<PostResult?>(new(postId, "", "", "ok", [link, link, link with { Url = link.Url + "2" }], [], [], [], default));
    }

    public Task<PostResult> QueueAcceptanceAsync(SelectionBatch batch, ArticlePost post, CancellationToken token) => throw new NotSupportedException();

    public Task<PostResult> AcceptAsync(SelectionBatch batch, ArticlePost post, CancellationToken token) => throw new NotSupportedException();

    public async Task<ClientDownloadResult> SendAsync(ClientDownloadRequest request, CancellationToken token)
    {
        Sent.Add(request);
        await Reply;
        return new(ClientDownloadStatus.Submitted, "OK");
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
