#:project ../src/HMoeViewer/HMoeViewer.csproj
#:property TargetFramework=net10.0
#:property PublishAot=false

using HMoeData.Models;
using HMoeData.Persistence;
using HMoeViewer.Core;
using HMoeViewer.Downloads;
using HMoeViewer.Extraction;
using HMoeViewer.Persistence;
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

{
    var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"dates-{Guid.NewGuid():N}"));
    var path = Path.Combine(directory.FullName, "current.db");
    var session = path + ".session.json";
    var first = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);
    var second = first.AddDays(1);
    var third = second.AddDays(1);
    var repository = new SqlitePostRepository();
    var model = new MainViewModel(repository, new TestStore()) { DatabasePath = path, AutoSave = false };
    try
    {
        HMoeDbStore.SavePosts(path, [TestStore.CreatePost(1)], new(first, false));
        File.Delete(session);
        HMoeDbStore.SavePosts(path, [TestStore.CreatePost(2)], new(second, true));
        HMoeDbStore.SavePosts(path, [TestStore.CreatePost(3)], new(third, true));
        await model.LoadAsync();
        Check(File.Exists(session) && model.CurrentBatch?.WriteTime == first
            && model.DisplayedGroups.Select(group => group.Date).SequenceEqual(
                new[] { third, second, first }.Select(time => DateOnly.FromDateTime(time.LocalDateTime))),
            "Incremental writes preserve the legacy batch and all dates without opening Viewer between runs");
        Check(HMoeDbStore.LoadAllPosts(path).OrderBy(post => post.Id)
            .Select(post => post.WriteTime).SequenceEqual([first, second, third]),
            "Earlier acquisition times remain unchanged in SQLite");
        model.SearchText = "Test 1";
        Check(model.DisplayedGroups is [{ Items.Count: 1 }] && model.DisplayedItems.Single().DisplayIndex is 0,
            "Search drops empty headers without counting them as posts");
        model.DisplayedItems.Single().IsSelected = false;
        Check(await model.SaveAsync() && HMoeDbStore.LoadNewPosts(path).Single(post => post.Id is 1).IsSelected is PostSelectionState.Unselected,
            "Older group saves against its actual database write time");
        model.SearchText = "";
        HMoeDbStore.SavePosts(path, [TestStore.CreatePost(4)], new(third.AddMinutes(1), true));
        await model.LoadAsync();
        Check(model.DisplayedGroups is [{ Items.Count: 2 }, { Items.Count: 1 }, { Items.Count: 1 }]
            && model.DisplayedItems.Select(item => item.Post.Id).SequenceEqual([3, 4, 2, 1]),
            "Same-day additions share a header and retain publication order");
        var metadata = File.ReadAllText(session);
        HMoeDbStore.SavePosts(path, [], new(third.AddHours(1), false));
        Check(File.ReadAllText(session) == metadata, "Empty crawl does not reset the session");
        var next = third.AddMinutes(1).AddTicks(1);
        HMoeDbStore.SavePosts(path, [TestStore.CreatePost(5)], new(next, false));
        await model.LoadAsync();
        Check(model.CurrentBatch?.WriteTime == next && model.DisplayedItems.Single().Post.Id is 5,
            "Full session excludes earlier writes even within the same second");
        File.WriteAllText(session, metadata);
        Check(HMoeDbStore.LoadNewPosts(path).Single().Id is 5, "Stale metadata cannot reopen an older session");
        File.WriteAllText(session, $$"""{"FirstWriteTime":"{{first.AddHours(-1):O}}","LastWriteTime":"{{next:O}}"}""");
        Check(HMoeDbStore.LoadNewPosts(path).Single().Id is 5, "Missing session start cannot include unrelated dates");
        File.WriteAllText(session, "{");
        Check(HMoeDbStore.LoadNewPosts(path).Single().Id is 5, "Damaged metadata falls back to one precise batch");
        File.Delete(session);
        Check(HMoeDbStore.LoadNewPosts(path).Single().Id is 5 && !File.Exists(session),
            "Opening a legacy database does not write a sidecar");
    }
    finally
    {
        directory.Delete(recursive: true);
    }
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

    public Task<IReadOnlyList<Post>> LoadLatestAsync(string databasePath) =>
        Task.FromResult<IReadOnlyList<Post>>([CreatePost(1)]);

    public static Post CreatePost(int id)
    {
        var url = new Uri("https://example.invalid/");
        return new()
        {
            Id = id,
            Title = $"Test {id}",
            Url = url,
            Slug = "",
            CommentsCount = 0,
            Type = "",
            IsSelected = PostSelectionState.Selected,
            Thumbnail = new() { Id = "", Width = "", Height = "", Url = url, Visible = false },
            Author = new()
            {
                Id = 1,
                Uid = "",
                Name = "",
                Url = url,
                AvatarUrl = url,
                Des = "",
                CommentsCount = 0,
                PostsCount = 0,
                Point = 0,
                Medals = [],
                FollowersCount = 0,
                FansCount = 0,
                Role = new() { Color = "", Name = "" }
            },
            Cats = [],
            Tags = [],
            Excerpt = "",
            Content = "",
            Date = DateTimeOffset.UnixEpoch.AddDays(-id),
            ModifiedDate = default,
            Views = 0
        };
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
