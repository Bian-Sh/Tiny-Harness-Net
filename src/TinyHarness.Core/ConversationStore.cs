using System.Text.Json;

namespace TinyHarness.Core;

public sealed class MemoryConversationStore : IEditableConversationStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, ConversationSnapshot> sessions = new();

    public IReadOnlyList<ConversationSnapshot> Load() => sessions.Values.ToArray();
    public void Save(ConversationSnapshot conversation) => sessions[conversation.Id] = conversation;
    public bool Delete(Guid id) => sessions.TryRemove(id, out _);
}

public sealed class FileConversationStore(string directory) : IEditableConversationStore
{
    private const long MaxFileSize = 64 * 1024 * 1024;
    private readonly string directory = Path.GetFullPath(directory);

    public IReadOnlyList<ConversationSnapshot> Load()
    {
        if (!Directory.Exists(directory)) return [];
        var result = new List<ConversationSnapshot>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
            try
            {
                using var stream = File.OpenRead(path);
                if (stream.Length > MaxFileSize || JsonSerializer.Deserialize<ConversationSnapshot>(stream) is not { } item ||
                    item.Id != id || item.Messages is null || item.Selection is null) throw new InvalidDataException();
                result.Add(item);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("会话历史无法读取，原文件未改动。请检查数据目录。");
            }
        }
        return result;
    }

    public void Save(ConversationSnapshot conversation)
    {
        Directory.CreateDirectory(directory);
        var path = ConversationPath(conversation.Id);
        var stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, conversation);
                if (stream.Length > MaxFileSize) throw new IOException("本会话历史超过存储上限。");
                stream.Flush(flushToDisk: true);
            }
            File.Move(stage, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(stage); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal string? GetExistingPath(Guid id) => File.Exists(ConversationPath(id)) ? ConversationPath(id) : null;

    public bool Delete(Guid id)
    {
        try
        {
            var path = ConversationPath(id);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private string ConversationPath(Guid id) => Path.Combine(directory, id.ToString("N") + ".json");
}
