using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using HMoeData.Models;
using HMoeData.Persistence;
using HMoeViewer.Core;

namespace HMoeViewer.Persistence;

public sealed class SqlitePostRepository : IPostRepository
{
    public Task<IReadOnlyList<Post>> LoadLatestAsync(string databasePath) => Task.Run<IReadOnlyList<Post>>(() =>
    {
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("数据库不存在，请选择 current.db。", databasePath);
        return [.. HMoeDbStore.LoadNewPosts(databasePath)];
    });

    public Task SaveAsync(string databasePath, IReadOnlyList<PostSelection> selections) => selections.Count is 0
        ? Task.CompletedTask
        : HMoeDbStore.SaveSelectionsAsync(databasePath,
            selections.Select(selection => (selection.Id, selection.State, selection.WriteTime)));
}
