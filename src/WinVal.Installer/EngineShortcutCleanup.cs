using WinVal.Shared;

internal static class EngineShortcutCleanup
{
    internal static void RemoveForFreshInstall(bool installedHere, string commonDesktop, string commonStartMenu)
    {
        if (!installedHere) return;
        if (!Path.IsPathFullyQualified(commonDesktop) || !Path.IsPathFullyQualified(commonStartMenu))
            throw new IOException("The common Windows shortcut directories are unavailable.");

        var desktopLink = Path.Combine(commonDesktop, "VeraCrypt.lnk");
        if (File.Exists(desktopLink))
        {
            VerifiedInstallFiles.CheckDirectoryChain(commonDesktop);
            File.Delete(desktopLink);
        }

        var startMenuFolder = Path.Combine(commonStartMenu, "Programs", "VeraCrypt");
        if (Directory.Exists(startMenuFolder))
        {
            // Pin the scope to this specific directory under the common Programs folder.
            // Directory.Delete does not recurse through child junctions.
            VerifiedInstallFiles.CheckDirectoryChain(startMenuFolder);
            Directory.Delete(startMenuFolder, recursive: true);
        }
    }
}
