using System;

namespace SKYNET.Content
{
    /// <summary>
    /// What the content manifest never covers: files the user, the game or SKYNET itself writes into the game folder. The index skips them
    /// and the launcher never deletes them as "extra". Paths are relative and '/' separated; comparison is case-insensitive.
    /// </summary>
    public static class ContentExclusions
    {
        private static readonly string[] ExcludedFolders =
        {
            "addons",             // addons the user adds under the game folder
            "steamapps",          // Steam's own bookkeeping and workshop content
            "SKYNET",             // the launcher's folder next to the exe (steam_api.ini and its log)
            "skynet_ws",          // hosted workshop packages unpacked for the game
            "dota_addons",        // user addons
            ".skynet-update",     // the launcher's staging area
            "logs", "crashes", "replays", "screenshots", "save", "shadercache"
        };

        private static readonly string[] ExcludedExtensions = { ".log", ".dmp", ".mdmp", ".tmp", ".part" };

        private static readonly string[] CfgUserPrefixes = { "user_", "config", "autoexec", "machine_convars", "video", "boot_" };

        public static bool IsExcludedFolder(string relFolder)
        {
            if (string.IsNullOrEmpty(relFolder))
            {
                return false;
            }

            foreach (var segment in relFolder.Split('/'))
            {
                foreach (var folder in ExcludedFolders)
                {
                    if (string.Equals(segment, folder, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool IsExcluded(string rel)
        {
            if (string.IsNullOrEmpty(rel))
            {
                return true;
            }

            var slash = rel.LastIndexOf('/');
            var folder = slash < 0 ? string.Empty : rel.Substring(0, slash);
            var name = slash < 0 ? rel : rel.Substring(slash + 1);
            if (IsExcludedFolder(folder))
            {
                return true;
            }

            foreach (var extension in ExcludedExtensions)
            {
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // the shadow copy and settings of the hook sit beside the game exe
            if (name.StartsWith("SKYNET", StringComparison.OrdinalIgnoreCase)
                && (folder.Length == 0 || folder.EndsWith("bin/win64", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            if (string.Equals(name, "steam_api.ini", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // user settings under a cfg folder
            if (string.Equals(folder, "cfg", StringComparison.OrdinalIgnoreCase) || folder.EndsWith("/cfg", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var prefix in CfgUserPrefixes)
                {
                    if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                if (name.EndsWith(".vcfg", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
