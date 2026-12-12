using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using HMoeViewer.Core;
using HMoeViewer.Extraction;

namespace HMoeViewer.Persistence;

public sealed class WorkerArticleReviewService(BrowserWorkerClient worker) : IArticleReviewService
{
    public event Action<SelectionBatch, int>? BodyCached
    {
        add => worker.BodyCached += value;
        remove => worker.BodyCached -= value;
    }

    public bool IsBodyCached(SelectionBatch batch, int postId) => File.Exists(Path.Combine(ArticleReviewService.GetArticleDirectory(batch, postId), "body.html"));

    public void QueueCache(SelectionBatch batch, Post post) => _ = QueueAsync(batch, post);

    private async Task QueueAsync(SelectionBatch batch, Post post)
    {
        try
        {
            _ = await worker.InvokeAsync(new(Guid.NewGuid().ToString("N"), "queue", batch, post)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A foreground article request reports the failure and can be retried.
        }
    }

    public async Task<PostResult> QueueAcceptanceAsync(SelectionBatch batch, Post post, CancellationToken token = default) =>
        (await worker.InvokeAsync(new(Guid.NewGuid().ToString("N"), "queue-accept", batch, post), token).ConfigureAwait(false)).Result!;

    public Task WaitForQueuedCacheAsync(CancellationToken token = default) =>
        worker.InvokeAsync(new(Guid.NewGuid().ToString("N"), "wait"), token);

    public Task<CachedArticle> GetArticleAsync(SelectionBatch batch, Post post, CancellationToken token = default) =>
        worker.GetArticleAsync(new(Guid.NewGuid().ToString("N"), "article", batch, post), token);

    public async Task<PostResult> AcceptAsync(SelectionBatch batch, Post post, CancellationToken token = default) =>
        (await worker.InvokeAsync(new(Guid.NewGuid().ToString("N"), "accept", batch, post), token).ConfigureAwait(false)).Result!;

    public Task<PostResult?> ReadAcceptanceAsync(SelectionBatch batch, int postId, CancellationToken token = default) =>
        ArticleReviewService.ReadCachedAcceptanceAsync(batch, postId, token);
}
