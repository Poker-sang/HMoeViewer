using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HMoeViewer.Downloads;
using HMoeViewer.Extraction;

namespace HMoeViewer.Core;

public partial class MainViewModel
{
    public IClientDownloadService? ClientDownloads { get; init; }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(SendAllToClientCommand))]
    public partial bool IsSendingToClient { get; set; }

    private bool CanSendAllToClient() => !IsSendingToClient && IsDownload && ClientDownloads is not null && Articles is not null && CurrentBatch is not null;

    [RelayCommand(CanExecute = nameof(CanSendAllToClient))]
    public async Task SendAllToClientAsync()
    {
        if (!CanSendAllToClient() || CurrentBatch is not { } batch || Articles is not { } articles || ClientDownloads is not { } client)
            return;
        // Bulk sending skips recorded submissions; individual cards still allow resending.
        var items = _allItems.Where(item => item.IsPendingDownloadReview && !item.IsDownloaded).ToArray();
        var sent = new Dictionary<ClientDownloadRequest, ClientDownloadStatus>();
        var token = _batchLifetime.Token;
        IsSendingToClient = true;
        Status = "批量发送已排队，等待正文和下载链接获取完成。";
        var gateEntered = false;
        try
        {
            await _articleBatchGate.WaitAsync(token);
            gateEntered = true;
            await articles.WaitForQueuedCacheAsync(token);
            for (var index = 0; index < items.Length; ++index)
            {
                token.ThrowIfCancellationRequested();
                var item = items[index];
                // Recheck after waiting: progress can change while background work runs.
                if (!item.IsPendingDownloadReview || item.IsDownloaded)
                    continue;
                Status = $"发送到客户端 {index + 1}/{items.Length}：{item.Title}";
                if (item.DownloadLinks.Count is 0)
                {
                    try
                    {
                        var result = await articles.AcceptAsync(batch, new(item.Post.Id, item.Title, item.Post.Url.AbsoluteUri), token);
                        token.ThrowIfCancellationRequested();
                        item.Acceptance = result;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        Status = $"#{item.Post.Id}：{ex.Message}";
                        continue;
                    }
                    if (item.IsDownloaded)
                        continue;
                }

                foreach (var link in item.DownloadLinks.Where(link => BaiduClientDownloadService.Supports(link.Url)))
                {
                    token.ThrowIfCancellationRequested();
                    if (!item.IsPendingDownloadReview)
                        break;
                    var request = new ClientDownloadRequest(link.Url, link.ExtractionCode);
                    try
                    {
                        if (!sent.TryGetValue(request, out var status))
                        {
                            var result = await client.SendAsync(request, token);
                            token.ThrowIfCancellationRequested();
                            status = result.Status;
                            sent.Add(request, status);
                            Status = $"#{item.Post.Id}：{result.Message}";
                        }
                        if (status is ClientDownloadStatus.Submitted)
                            _ = await MarkDownloadedAsync(item);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        token.ThrowIfCancellationRequested();
                        Status = $"#{item.Post.Id}：{ex.Message}";
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            Status = "批量发送已结束。";
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
                Status = "批量发送已取消。";
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Status = $"批量发送失败：{ex.Message}";
        }
        finally
        {
            if (gateEntered)
                _ = _articleBatchGate.Release();
            IsSendingToClient = false;
        }
    }

    public async Task SendToClientAsync(Link link, PostItemViewModel? item = null)
    {
        if (IsSendingToClient || item is not null && !_allItems.Contains(item))
            return;
        if (ClientDownloads is null)
        {
            Status = "客户端下载服务未启用。";
            return;
        }
        IsSendingToClient = true;
        var token = _batchLifetime.Token;
        Status = "正在后台发送到百度网盘客户端。";
        try
        {
            var result = await ClientDownloads.SendAsync(new(link.Url, link.ExtractionCode), token);
            if (token.IsCancellationRequested)
                return;
            Status = result.Message;
            if (result.Status is not ClientDownloadStatus.Submitted)
                return;
            if (item is not null)
                _ = await MarkDownloadedAsync(item);
            else
                foreach (var owner in _allItems.Where(candidate => candidate.DownloadLinks.Contains(link)))
                    _ = await MarkDownloadedAsync(owner);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Status = $"发送到客户端失败：{ex.Message}";
        }
        finally
        {
            IsSendingToClient = false;
        }
    }
}
