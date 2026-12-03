using HalerithAddonClient.Core.Platform;

namespace HalerithAddonClient.Core;

public static class ClientUpdateFallback
{
    public const string PlatformPage = "https://halerith.com/products/addon/client/";
    public static bool NeedsDownloadPage() => NeedsDownloadPage(PlatformServices.Current.Updates.Platform,
        PlatformServices.Current.Paths.InstallDirectory, File.Exists);
    internal static bool NeedsDownloadPage(string platform, string directory, Func<string, bool> exists)
        => (platform is "windows" or "linux") && !exists(Path.Combine(directory,
            platform == "windows" ? WindowsUpdateTrust.HelperName : "halerith-helper"));

    public static string ResolvePage(HealthLauncherInfo update)
    {
        if (!Uri.TryCreate(update.ReleasePageUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return PlatformPage;
        var expected = "/halerith/Halerith-Addon-Client/releases/tag/v" + update.Version;
        return uri.Host == "github.com" && uri.AbsolutePath == expected ? uri.AbsoluteUri : PlatformPage;
    }
}
