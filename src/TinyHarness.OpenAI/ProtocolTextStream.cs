using System.Text;
using TinyHarness.Core;
using static TinyHarness.OpenAI.OpenAiAdapter;

namespace TinyHarness.OpenAI;

/// <summary>文本按分块顺序发布。增量和完整快照不重复发布，补尾文本不能插到后续块之后。</summary>
internal sealed class ProtocolTextStream(CredentialGuard.Redactor redactor, bool reasoning)
{
    private sealed class Block
    {
        internal readonly StringBuilder Text = new();
        internal int Emitted;
        internal bool Closed;
    }

    private readonly SortedDictionary<(int Item, int Part), Block> blocks = [];
    private (int Item, int Part)? lastEmitted;
    private int total;

    internal bool HasText => blocks.Values.Any(block => !string.IsNullOrWhiteSpace(block.Text.ToString()));

    internal void Append(int item, int part, string text)
    {
        var block = Get(item, part);
        if (block.Closed) throw InvalidResponse();
        Add(block, text);
    }

    internal void Snapshot(int item, int part, string text, bool closed)
    {
        var block = Get(item, part);
        if (!text.StartsWith(block.Text.ToString(), StringComparison.Ordinal) || block.Closed && text.Length != block.Text.Length)
            throw InvalidResponse();
        Add(block, text[block.Text.Length..]);
        block.Closed |= closed;
    }

    internal void Close(int item, int part) => Get(item, part).Closed = true;

    internal string Part(int item, int part) => blocks.TryGetValue((item, part), out var block) ? block.Text.ToString() : "";

    internal KeyValuePair<int, string>[] Parts(int item) => blocks.Where(entry => entry.Key.Item == item)
        .Select(entry => KeyValuePair.Create(entry.Key.Part, entry.Value.Text.ToString())).ToArray();

    private Block Get(int item, int part)
    {
        var key = (item, part);
        if (part >= 64) throw InvalidResponse();
        if (blocks.TryGetValue(key, out var block)) return block;
        if (blocks.Count >= 192 || lastEmitted is { } last && key.CompareTo(last) < 0) throw InvalidResponse();
        blocks.Add(key, block = new());
        return block;
    }

    private void Add(Block block, string text)
    {
        if (text.Length > 2_000_000 - total) throw InvalidResponse();
        block.Text.Append(text);
        total += text.Length;
    }

    internal void Emit(List<ModelEvent> events, bool completed = false)
    {
        foreach (var (key, block) in blocks)
        {
            if (block.Emitted < block.Text.Length)
            {
                var tail = block.Text.ToString(block.Emitted, block.Text.Length - block.Emitted);
                block.Emitted = block.Text.Length;
                lastEmitted = key;
                Push(redactor.Push(tail));
            }
            if (!completed && !block.Closed) break;
        }
        if (completed) Push(redactor.Flush());

        void Push(string value)
        {
            if (value.Length > 0) events.Add(reasoning ? new ThinkingDelta(value) : new TextDelta(value));
        }
    }
}
