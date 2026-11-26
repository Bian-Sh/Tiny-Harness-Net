using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TinyHarness.WeChat;

public sealed class MemoryWechatStateStore(WechatState? initial = null) : IWechatStateStore
{
    private WechatState state = WechatStateRules.Snapshot(initial ?? WechatState.Empty);

    public Task<WechatState> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Volatile.Read(ref state));
    }

    public Task SaveAsync(WechatState value, CancellationToken cancellationToken)
    {
        var snapshot = WechatStateRules.Snapshot(value);
        cancellationToken.ThrowIfCancellationRequested();
        Volatile.Write(ref state, snapshot);
        return Task.CompletedTask;
    }
}

/// <summary>整体保护绑定、游标和去重记录；验证并写入临时文件后才替换旧状态。</summary>
public sealed class WechatFileStateStore(string path, Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect) : IWechatStateStore
{
    private const int MaxFileSize = 64 * 1024 * 1024;
    private readonly string filePath = Path.GetFullPath(path);
    private readonly Func<byte[], byte[]> protector = protect ?? throw new ArgumentNullException(nameof(protect));
    private readonly Func<byte[], byte[]> unprotector = unprotect ?? throw new ArgumentNullException(nameof(unprotect));

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Envelope(int Version, WechatState State);

    public async Task<WechatState> LoadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] encrypted;
        try
        {
            await using var file = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                bufferSize: 4096, useAsync: true);
            if (file.Length is < 1 or > MaxFileSize) throw new InvalidDataException("受保护的微信状态大小无效。");
            encrypted = new byte[checked((int)file.Length)];
            await file.ReadExactlyAsync(encrypted, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return WechatState.Empty; }
        catch (DirectoryNotFoundException) { return WechatState.Empty; }

        byte[]? plain = null;
        try
        {
            plain = unprotector(encrypted);
            if (plain is not { Length: > 0 and <= MaxFileSize } || plain.AsSpan().SequenceEqual(encrypted) ||
                JsonSerializer.Deserialize<Envelope>(plain) is not { Version: 1, State: not null } envelope)
                throw new InvalidDataException("受保护的微信状态格式无效。");
            return WechatStateRules.Snapshot(envelope.State);
        }
        catch (Exception error) when (error is JsonException or CryptographicException or ArgumentException)
        {
            throw new InvalidDataException("无法读取受保护的微信状态，原文件未修改。");
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    public async Task SaveAsync(WechatState state, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = WechatStateRules.Snapshot(state);
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, snapshot));
        byte[] encrypted;
        try
        {
            encrypted = protector(plain);
            if (encrypted is not { Length: > 0 and <= MaxFileSize } || encrypted.AsSpan().SequenceEqual(plain))
                throw new CryptographicException("微信状态未获得有效保护。");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }

        var temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var ownsTemporary = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true))
            {
                ownsTemporary = true;
                await file.WriteAsync(encrypted, cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, filePath, overwrite: true);
            ownsTemporary = false;
        }
        finally
        {
            if (ownsTemporary)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}

internal static class WechatStateRules
{
    internal const int MaxCursorLength = 65536;
    internal const int MaxSeen = 32768;

    internal static WechatState Snapshot(WechatState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Binding is { } binding) WechatILinkClient.ValidateBinding(binding);
        if (state.Cursor is not { Length: <= MaxCursorLength } || state.SeenMessageIds is not { Count: <= MaxSeen } ids ||
            (state.Binding is null && (state.Cursor.Length != 0 || ids.Count != 0)))
            throw new InvalidDataException("微信游标或去重记录无效。");
        var copy = ids.ToArray();
        if (copy.Any(id => !WechatInboundParser.ValidIdentity(id)) || copy.Distinct(StringComparer.Ordinal).Count() != copy.Length)
            throw new InvalidDataException("微信去重记录包含无效身份。");
        return new(state.Binding, state.Cursor, Array.AsReadOnly(copy));
    }
}
