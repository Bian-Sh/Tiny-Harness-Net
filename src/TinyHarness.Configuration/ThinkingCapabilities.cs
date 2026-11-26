using System.Security.Cryptography;
using System.Text;

namespace TinyHarness.Configuration;

/// <summary>管理协议支持的思考档位、模型档案键与旧档位转换。</summary>
public static class ThinkingCapabilities
{
    public static IReadOnlyList<string> KnownLevels { get; } = Array.AsReadOnly(new[] { "default", "off", "minimal", "low", "medium", "high", "xhigh", "max" });

    public static IReadOnlyList<string> GetCandidates(string protocol, string? controlMode) => protocol switch
    {
        "anthropic-messages" when controlMode != "effort" => ["default", "off", "low", "medium", "high"],
        "anthropic-messages" => ["default", "off", "low", "medium", "high", "xhigh", "max"],
        _ => KnownLevels
    };

    public static string GetControlMode(string protocol, ModelProfile model) =>
        protocol != "anthropic-messages" || model.ThinkingMode == "effort" ? "effort" : "budget";

    public static string GetProfileKey(string protocol, string endpoint, string model)
    {
        endpoint = endpoint.Trim().TrimEnd('/');
        if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) endpoint = uri.AbsoluteUri.TrimEnd('/');
        var scope = string.Join('\n', protocol, endpoint, model.Trim());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    internal static string MigrateSelection(string protocol, string? selected, string? legacy, IReadOnlyList<string> supported)
    {
        var useLegacy = string.IsNullOrWhiteSpace(selected);
        var level = (useLegacy ? legacy : selected)?.Trim();
        if (useLegacy && level == "off" && protocol != "anthropic-messages") level = "default";
        if (useLegacy && level == "minimal" && protocol == "anthropic-messages") level = "low";
        return level is not null && supported.Contains(level) ? level : supported.Contains("default") ? "default" : supported[0];
    }
}
