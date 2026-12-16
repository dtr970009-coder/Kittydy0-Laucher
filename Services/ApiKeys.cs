using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace KittyDy0Launcher;

/// <summary>Quản lý API key; key do người dùng nhập được bảo vệ bằng DPAPI theo tài khoản Windows hiện tại.</summary>
public static class ApiKeys
{
    private const string EntropyText = "KittyDy0Launcher.CurseForge.v1";

    public static string Resolve(AppConfig config)
    {
        var user = Unprotect(config.CurseForgeApiKeyProtected);
        if (!string.IsNullOrWhiteSpace(user)) return user;

        var embedded = Assembly.GetExecutingAssembly()
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(x => x.Key == "CurseForgeKey")?.Value;
        if (!string.IsNullOrWhiteSpace(embedded)) return embedded.Trim();

        return Environment.GetEnvironmentVariable("CURSEFORGE_API_KEY")?.Trim() ?? "";
    }

    public static void SetUserKey(AppConfig config, string? key) =>
        config.CurseForgeApiKeyProtected = Protect(key?.Trim() ?? "");

    private static string Protect(string value)
    {
        if (value.Length == 0) return "";
        var bytes = Encoding.UTF8.GetBytes(value);
        var entropy = Encoding.UTF8.GetBytes(EntropyText);
        return Convert.ToBase64String(ProtectedData.Protect(bytes, entropy, DataProtectionScope.CurrentUser));
    }

    private static string Unprotect(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(value),
                Encoding.UTF8.GetBytes(EntropyText), DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch { return ""; }
    }
}
