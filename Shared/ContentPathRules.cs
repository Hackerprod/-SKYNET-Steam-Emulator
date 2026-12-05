using System;
using System.IO;

namespace SKYNET.Content
{
    /// <summary>
    /// Rules for the relative paths of the content manifest ('/' separated). Shared by the server index and the launcher, so both
    /// refuse the same hostile names. Written for C# 7.3 without Span: the launcher targets .NET Framework.
    /// </summary>
    public static class ContentPathRules
    {
        public const int MaxPathChars = 1024;
        public const int MaxSegmentChars = 255;
        public const string ReservedChars = "<>\"|?*";

        private static readonly string[] Devices =
        {
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
            "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        /// <summary>One file or folder name: no separators, no stream or drive syntax, no control characters, no trailing dot or space, no device name.</summary>
        public static bool IsSafeSegment(string segment)
        {
            if (string.IsNullOrEmpty(segment) || segment.Length > MaxSegmentChars || segment == "." || segment == "..")
            {
                return false;
            }

            if (segment[segment.Length - 1] == '.' || segment[segment.Length - 1] == ' ')
            {
                return false;
            }

            foreach (var c in segment)
            {
                if (c < 0x20 || c == '/' || c == '\\' || c == ':' || ReservedChars.IndexOf(c) >= 0)
                {
                    return false;
                }
            }

            var dot = segment.IndexOf('.');
            var stem = dot < 0 ? segment : segment.Substring(0, dot);
            stem = stem.TrimEnd(' ');
            foreach (var device in Devices)
            {
                if (string.Equals(stem, device, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>A manifest path: relative, '/' separated, every segment safe, never absolute, never leaving the root.</summary>
        public static bool IsValidRelative(string rel)
        {
            if (string.IsNullOrEmpty(rel) || rel.Length > MaxPathChars)
            {
                return false;
            }

            var start = 0;
            for (var i = 0; i <= rel.Length; i++)
            {
                if (i == rel.Length || rel[i] == '/')
                {
                    if (!IsSafeSegment(rel.Substring(start, i - start)))
                    {
                        return false;
                    }

                    start = i + 1;
                }
            }

            return true;
        }

        /// <summary>Joins a valid relative path under a root and proves the result stays inside it. False for anything else.</summary>
        public static bool TryResolve(string root, string rel, out string full)
        {
            full = string.Empty;
            if (string.IsNullOrEmpty(root) || !IsValidRelative(rel))
            {
                return false;
            }

            try
            {
                var normalRoot = Path.GetFullPath(root).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                var candidate = Path.GetFullPath(Path.Combine(normalRoot, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!candidate.StartsWith(normalRoot, StringComparison.OrdinalIgnoreCase) || candidate.Length == normalRoot.Length)
                {
                    return false;
                }

                full = candidate;
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (NotSupportedException)
            {
                return false;
            }
            catch (PathTooLongException)
            {
                return false;
            }
        }
    }
}
