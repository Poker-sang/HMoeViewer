using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using HMoeData.Models;

namespace HMoeViewer.Core;

public partial class MainViewModel
{
    private readonly Dictionary<int, (PostSelectionState State, TemporaryReviewStage ReviewStage)> _knownStates = [];
    private readonly List<SelectionChange> _pendingHistory = [];
    private readonly ObservableCollection<UndoHistoryEntry> _undoHistory = [];
    private readonly ObservableCollection<UndoHistoryEntry> _redoHistory = [];
    private Task<bool>? _historyTask;
    private bool _isApplyingState;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsBusy))]
    public partial bool IsRecordingHistory { get; set; }

    /// <summary>当前批次的撤回记录，最新操作在前；任意一条均可单独撤回，但执行前必须匹配记录的操作后状态。</summary>
    public ReadOnlyObservableCollection<UndoHistoryEntry> UndoHistory => field ??= new(_undoHistory);

    /// <summary>撤回产生的恢复栈；任意一条均可在状态匹配时恢复，新操作会清空此栈。</summary>
    public ReadOnlyObservableCollection<UndoHistoryEntry> RedoHistory => field ??= new(_redoHistory);

    private bool CanUndo() => _undoHistory.Count > 0;

    private bool CanRedo() => _redoHistory.Count > 0;

    private static SelectionChange ReverseChange(SelectionChange change) => new(
        Guid.NewGuid(), change.PostId, change.After, change.Before, DateTimeOffset.UtcNow,
        change.OperationId, change.AfterReviewStage, change.BeforeReviewStage);

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (CanUndo())
            ReplayHistoryChange(_undoHistory[0]);
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (CanRedo())
            ReplayHistoryChange(_redoHistory[0]);
    }

    private void ReplayHistoryChange(UndoHistoryEntry entry)
    {
        var (source, target) = entry.IsRedo ? (_redoHistory, _undoHistory) : (_undoHistory, _redoHistory);
        var index = source.IndexOf(entry);
        var action = entry.IsRedo ? "恢复" : "撤回";
        if (index < 0)
        {
            Status = $"无法{action}：该操作已不在当前记录中。";
            return;
        }
        var original = entry.Change;
        var item = _allItems.FirstOrDefault(item => item.Post.Id == original.PostId);
        if (item is null)
        {
            Status = $"无法{action} #{original.PostId}：作品已不在当前批次中。";
            return;
        }
        // Validate the entire recorded state, including temporary flags, immediately before replay.
        // A rejected operation must leave the item, both stacks and persisted history untouched.
        if (item.State != original.After || original.AfterReviewStage is { } stage && item.ReviewStage != stage)
        {
            Status = $"无法{action} #{original.PostId}：当前选择状态或临时标记与记录不一致，请先处理相关的后续操作。";
            return;
        }
        var change = ReverseChange(original);
        source.RemoveAt(index);
        target.Insert(0, new(change, item.Title, ReplayHistoryChange, !entry.IsRedo));
        Status = $"已{action} #{original.PostId} 的此条操作。";
        _ = ApplyStateAsync(item, change.After, change.AfterReviewStage ?? item.ReviewStage, change);
    }

    private void RestoreUndoHistory(IReadOnlyList<SelectionChange> changes)
    {
        // Resolve reversals by operation ID, then display surviving entries in reverse log order.
        var undo = new HashSet<Guid>();
        var redo = new HashSet<Guid>();
        foreach (var change in changes)
        {
            if (change.RevertsOperationId is not { } reverted)
            {
                _ = undo.Add(change.OperationId);
                redo.Clear();
            }
            else if (undo.Remove(reverted))
                _ = redo.Add(change.OperationId);
            else if (redo.Remove(reverted))
                _ = undo.Add(change.OperationId);
        }
        // Keep mismatched records visible: another per-item reversal may make them applicable again.
        // Every replay validates current state, including after restarting or refreshing crawler data.
        var titles = _allItems.ToDictionary(item => item.Post.Id, item => item.Title);
        _undoHistory.Clear();
        _redoHistory.Clear();
        for (var index = changes.Count - 1; index >= 0; --index)
        {
            var change = changes[index];
            var isRedo = redo.Contains(change.OperationId);
            if (!isRedo && !undo.Contains(change.OperationId))
                continue;
            var entries = isRedo ? _redoHistory : _undoHistory;
            entries.Add(new(change, titles.GetValueOrDefault(change.PostId, "作品已不在当前批次"), ReplayHistoryChange, isRedo));
        }
        RedoCommand.NotifyCanExecuteChanged();
    }

    private Task<bool> FlushHistoryAsync()
    {
        if (_historyTask is { IsCompleted: false })
            return _historyTask;
        if (_pendingHistory.Count is 0)
            return Task.FromResult(true);
        return _historyTask = PersistHistoryAsync();
    }

    private async Task<bool> PersistHistoryAsync()
    {
        IsRecordingHistory = true;
        try
        {
            if (CurrentBatch is not { } batch)
                throw new InvalidOperationException("尚未加载写入批次，不能记录状态修改。");
            while (_pendingHistory.Count > 0)
            {
                var changes = _pendingHistory.ToArray();
                await history.AppendAsync(batch, changes);
                _pendingHistory.RemoveRange(0, changes.Length);
                SaveCommand.NotifyCanExecuteChanged();
            }
            return true;
        }
        catch (Exception ex)
        {
            Status = $"操作历史保存失败，请点击保存重试：{ex.Message}";
            return false;
        }
        finally
        {
            IsRecordingHistory = false;
        }
    }
}
