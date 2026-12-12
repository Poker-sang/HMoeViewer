using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using SQLite;

namespace HMoeData.Persistence;

public static partial class HMoeDbStore
{
    private static SessionWindow? ReadSession(SQLiteConnection connection, string databasePath)
    {
        var posts = connection.Table<PostRow>();
        if (posts.OrderByDescending(row => row.WriteTimeUnixTimeSeconds).FirstOrDefault() is not { } latest)
            return null;

        // Distinct writes can share the indexed second. Compare the full timestamps.
        var seconds = latest.WriteTimeUnixTimeSeconds;
        var last = posts.Where(row => row.WriteTimeUnixTimeSeconds == seconds).Deferred().Max(row => Time(row.WriteTime));
        var path = databasePath + ".session.json";
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                var session = JsonSerializer.Deserialize(stream, SessionJsonContext.Default.SessionWindow);
                if (session is not null && session.LastWriteTime == last && session.FirstWriteTime < last)
                {
                    var firstSeconds = session.FirstWriteTime.ToUnixTimeSeconds();
                    if (posts.Where(row => row.WriteTimeUnixTimeSeconds == firstSeconds).Deferred()
                        .Any(row => Time(row.WriteTime) == session.FirstWriteTime))
                        return session;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Legacy, unavailable or mismatched metadata must not pull in earlier sessions.
        }
        return new(last, last);
    }

    private static void WriteSession(string databasePath, SessionWindow session)
    {
        var path = databasePath + ".session.json";
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(session, SessionJsonContext.Default.SessionWindow));
        File.Move(temporary, path, true);
    }
}

internal sealed record SessionWindow(DateTimeOffset FirstWriteTime, DateTimeOffset LastWriteTime);

[JsonSourceGenerationOptions(RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SessionWindow))]
internal partial class SessionJsonContext : JsonSerializerContext;
