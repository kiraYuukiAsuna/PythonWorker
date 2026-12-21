using System.Runtime.InteropServices;

namespace PythonWorkerManager
{
    internal sealed class PythonResolutionEnvironment
    {
        private static readonly Func<string, bool> DefaultFileExists = File.Exists;

        public OSPlatform Platform { get; init; } = GetCurrentPlatform();
        public Func<string, bool> FileExists { get; init; } = DefaultFileExists;
        public Func<string, bool> DirectoryExists { get; init; } = Directory.Exists;
        public Func<string, bool>? IsExecutable { get; init; }
        public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;
        public string CurrentDirectory { get; init; } = Directory.GetCurrentDirectory();
        public string BaseDirectory { get; init; } = AppContext.BaseDirectory;

        public bool IsWindows => Platform == OSPlatform.Windows;

        internal bool IsExecutableFile(string path)
        {
            if (!FileExists(path))
            {
                return false;
            }

            if (IsWindows)
            {
                return true;
            }

            if (IsExecutable is not null)
            {
                return IsExecutable(path);
            }

            if (!OperatingSystem.IsWindows() && ReferenceEquals(FileExists, DefaultFileExists))
            {
                return HasUnixExecuteBit(path);
            }

            return true;
        }

        private static bool HasUnixExecuteBit(string path)
        {
            if (OperatingSystem.IsWindows())
            {
                return true;
            }

            try
            {
                var mode = File.GetUnixFileMode(path);
                return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            }
            catch
            {
                return false;
            }
        }

        private static OSPlatform GetCurrentPlatform()
        {
            if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
            if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
            return OSPlatform.Linux;
        }
    }

    internal static class PythonExecutableResolver
    {
        public static string Resolve(
            string? pythonExecutable,
            string? scriptPath = null,
            PythonResolutionEnvironment? environment = null)
        {
            var env = environment ?? new PythonResolutionEnvironment();
            var isWindows = env.IsWindows;
            var candidate = pythonExecutable?.Trim();

            var preferPython3 = string.Equals(candidate, "python3", StringComparison.OrdinalIgnoreCase)
                || string.Equals(candidate, "python3.exe", StringComparison.OrdinalIgnoreCase);

            var isBareDefault = string.IsNullOrEmpty(candidate)
                || string.Equals(candidate, "python", StringComparison.OrdinalIgnoreCase)
                || (isWindows && string.Equals(candidate, "python3", StringComparison.OrdinalIgnoreCase))
                || (!isWindows && (string.Equals(candidate, "python.exe", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(candidate, "python3.exe", StringComparison.OrdinalIgnoreCase)));

            if (!isBareDefault)
            {
                if (env.IsExecutableFile(candidate!))
                {
                    return NormalizeFullPath(candidate!, env);
                }

                if (env.DirectoryExists(candidate!))
                {
                    var fromDir = ProbePythonDirectory(candidate!, env);
                    if (fromDir != null)
                    {
                        return NormalizeFullPath(fromDir, env);
                    }
                }

                // On macOS/Linux, remap Windows-configured paths like .../Scripts/python.exe or ...\python.exe
                // to Unix bin/python3, bin/python, or default Unix Python resolution.
                if (!isWindows && IsWindowsPythonExePath(candidate!))
                {
                    var remapped = TryRemapWindowsPythonPathOnUnix(candidate!, env);
                    if (remapped != null)
                    {
                        return NormalizeFullPath(remapped, env);
                    }

                    return ResolveDefaultPython(scriptPath, env, preferPython3: true);
                }

                if (!ContainsDirectorySeparator(candidate!, isWindows))
                {
                    var fromPath = ProbePathForCommand(candidate!, env);
                    if (fromPath != null)
                    {
                        return NormalizeFullPath(fromPath, env);
                    }

                    if (!isWindows)
                    {
                        var fromStandard = ProbeStandardUnixDirsForCommand(candidate!, env);
                        if (fromStandard != null)
                        {
                            return fromStandard;
                        }
                    }
                }

                return candidate!;
            }

            return ResolveDefaultPython(scriptPath, env, preferPython3);
        }

        private static string ResolveDefaultPython(
            string? scriptPath,
            PythonResolutionEnvironment env,
            bool preferPython3)
        {
            var isWindows = env.IsWindows;

            // 1. Check active VIRTUAL_ENV first if set.
            var virtualEnv = env.GetEnvironmentVariable("VIRTUAL_ENV")?.Trim();
            if (!string.IsNullOrEmpty(virtualEnv))
            {
                var fromVenv = ProbePythonDirectory(virtualEnv, env);
                if (fromVenv != null)
                {
                    return NormalizeFullPath(fromVenv, env);
                }
            }

            // 2. Check script directory, current directory, and app base directory
            //    (including direct bin/Scripts layouts and .venv/venv subdirectories).
            foreach (var root in GetProbeRoots(scriptPath, env))
            {
                var direct = ProbePythonDirectory(root, env);
                if (direct != null)
                {
                    return NormalizeFullPath(direct, env);
                }

                foreach (var venvName in new[] { ".venv", "venv" })
                {
                    var venvRoot = CombinePath(root, venvName, isWindows);
                    var fromLocalVenv = ProbePythonDirectory(venvRoot, env);
                    if (fromLocalVenv != null)
                    {
                        return NormalizeFullPath(fromLocalVenv, env);
                    }
                }
            }

            // 3. Search PATH.
            string? fromPathDefault;
            if (isWindows)
            {
                // On Windows, prefer .exe and only fall back to .cmd/.bat (never match extensionless POSIX wrappers).
                var exeCandidates = preferPython3
                    ? new[] { "python3.exe", "python.exe" }
                    : new[] { "python.exe", "python3.exe" };
                var scriptCandidates = preferPython3
                    ? new[] { "python3.cmd", "python.cmd", "python3.bat", "python.bat" }
                    : new[] { "python.cmd", "python3.cmd", "python.bat", "python3.bat" };

                fromPathDefault = ProbePath(exeCandidates, env) ?? ProbePath(scriptCandidates, env);
            }
            else
            {
                fromPathDefault = ProbePath(new[] { "python3", "python" }, env);
            }

            if (fromPathDefault != null)
            {
                return NormalizeFullPath(fromPathDefault, env);
            }

            // 4. Standard macOS/Linux system and Homebrew locations (useful when GUI apps lack full PATH).
            if (!isWindows)
            {
                var standardPaths = env.Platform == OSPlatform.OSX
                    ? new[]
                    {
                        "/opt/homebrew/bin/python3",
                        "/usr/local/bin/python3",
                        "/Library/Frameworks/Python.framework/Versions/Current/bin/python3",
                        "/usr/bin/python3",
                        "/opt/homebrew/bin/python",
                        "/usr/local/bin/python",
                        "/usr/bin/python"
                    }
                    : new[]
                    {
                        "/usr/local/bin/python3",
                        "/usr/bin/python3",
                        "/bin/python3",
                        "/usr/local/bin/python",
                        "/usr/bin/python",
                        "/bin/python"
                    };

                foreach (var standardPath in standardPaths)
                {
                    if (env.IsExecutableFile(standardPath))
                    {
                        return standardPath;
                    }
                }
            }

            return isWindows ? "python" : "python3";
        }

        private static bool IsWindowsPythonExePath(string path)
        {
            var unixLike = path.Replace('\\', '/');
            var lastSlash = unixLike.LastIndexOf('/');
            if (lastSlash < 0)
            {
                return false;
            }

            var fileName = unixLike[(lastSlash + 1)..];
            return string.Equals(fileName, "python.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "python3.exe", StringComparison.OrdinalIgnoreCase);
        }

        private static string? TryRemapWindowsPythonPathOnUnix(string candidate, PythonResolutionEnvironment env)
        {
            var unixLike = candidate.Replace('\\', '/');
            var parentDir = GetDirectoryName(unixLike, isWindows: false);
            if (string.IsNullOrEmpty(parentDir))
            {
                return null;
            }

            var probeDirs = new List<string>();
            var normalizedParent = NormalizeFullPath(parentDir, env);
            var parentLeaf = GetFileName(parentDir, isWindows: false);
            if (string.Equals(parentLeaf, "Scripts", StringComparison.OrdinalIgnoreCase))
            {
                var venvRoot = GetDirectoryName(parentDir, isWindows: false);
                if (!string.IsNullOrEmpty(venvRoot))
                {
                    probeDirs.Add(venvRoot);
                }

                var normalizedVenvRoot = GetDirectoryName(normalizedParent, isWindows: false);
                if (!string.IsNullOrEmpty(normalizedVenvRoot)
                    && !string.Equals(normalizedVenvRoot, venvRoot, StringComparison.Ordinal))
                {
                    probeDirs.Add(normalizedVenvRoot);
                }
            }

            probeDirs.Add(parentDir);
            if (!string.Equals(normalizedParent, parentDir, StringComparison.Ordinal))
            {
                probeDirs.Add(normalizedParent);
            }

            foreach (var dir in probeDirs)
            {
                var found = ProbePythonDirectory(dir, env);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        private static string? ProbePythonDirectory(string rootDir, PythonResolutionEnvironment env)
        {
            var isWindows = env.IsWindows;
            var relativeCandidates = isWindows
                ? new[]
                {
                    @"Scripts\python.exe",
                    "python.exe",
                    @"Scripts\python3.exe",
                    "python3.exe"
                }
                : new[]
                {
                    "bin/python3",
                    "bin/python",
                    "python3",
                    "python"
                };

            foreach (var rel in relativeCandidates)
            {
                var fullPath = CombinePath(rootDir, rel, isWindows);
                if (env.IsExecutableFile(fullPath))
                {
                    return fullPath;
                }
            }

            return null;
        }

        private static string? ProbePathForCommand(string command, PythonResolutionEnvironment env)
        {
            if (env.IsWindows)
            {
                if (HasWindowsExecutableExtension(command))
                {
                    return ProbePath(new[] { command }, env);
                }

                return ProbePath(new[] { $"{command}.exe" }, env)
                    ?? ProbePath(new[] { $"{command}.cmd", $"{command}.bat" }, env);
            }

            return ProbePath(new[] { command }, env);
        }

        private static bool HasWindowsExecutableExtension(string command) =>
            command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || command.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || command.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        private static string? ProbePath(IReadOnlyList<string> executableNames, PythonResolutionEnvironment env)
        {
            var pathValue = env.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathValue))
            {
                return null;
            }

            var isWindows = env.IsWindows;
            var separator = isWindows ? ';' : ':';
            var entries = pathValue.Split(separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            foreach (var rawEntry in entries)
            {
                var entry = isWindows ? rawEntry.Trim('"') : rawEntry;
                if (string.IsNullOrWhiteSpace(entry))
                {
                    continue;
                }

                foreach (var exeName in executableNames)
                {
                    var candidate = CombinePath(entry, exeName, isWindows);
                    if (env.IsExecutableFile(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return null;
        }

        private static string? ProbeStandardUnixDirsForCommand(string command, PythonResolutionEnvironment env)
        {
            var dirs = env.Platform == OSPlatform.OSX
                ? new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin" }
                : new[] { "/usr/local/bin", "/usr/bin", "/bin" };

            foreach (var dir in dirs)
            {
                var candidate = CombinePath(dir, command, isWindows: false);
                if (env.IsExecutableFile(candidate))
                {
                    return candidate;
                }
            }

            return null;
        }

        private static IEnumerable<string> GetProbeRoots(string? scriptPath, PythonResolutionEnvironment env)
        {
            var comparer = env.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var seen = new HashSet<string>(comparer);

            if (!string.IsNullOrWhiteSpace(scriptPath))
            {
                var normalizedScriptPath = NormalizeFullPath(scriptPath, env);
                var scriptDir = GetDirectoryName(normalizedScriptPath, env.IsWindows);
                if (!string.IsNullOrWhiteSpace(scriptDir))
                {
                    var normalizedScriptDir = TrimTrailingSeparators(scriptDir, env.IsWindows);
                    if (seen.Add(normalizedScriptDir))
                    {
                        yield return normalizedScriptDir;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(env.CurrentDirectory))
            {
                var current = TrimTrailingSeparators(env.CurrentDirectory, env.IsWindows);
                if (!string.IsNullOrEmpty(current) && seen.Add(current))
                {
                    yield return current;
                }
            }

            if (!string.IsNullOrWhiteSpace(env.BaseDirectory))
            {
                var baseDir = TrimTrailingSeparators(env.BaseDirectory, env.IsWindows);
                if (!string.IsNullOrEmpty(baseDir) && seen.Add(baseDir))
                {
                    yield return baseDir;
                }
            }
        }

        internal static string NormalizeFullPath(string path, PythonResolutionEnvironment env)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            var isWindows = env.IsWindows;
            if (isWindows == OperatingSystem.IsWindows())
            {
                var baseDir = string.IsNullOrWhiteSpace(env.CurrentDirectory)
                    ? Directory.GetCurrentDirectory()
                    : env.CurrentDirectory;
                return Path.GetFullPath(path, baseDir);
            }

            var combined = IsPathRootedForPlatform(path, isWindows)
                ? path
                : CombinePath(env.CurrentDirectory, path, isWindows);
            return NormalizePathSegments(combined, isWindows);
        }

        private static bool IsPathRootedForPlatform(string path, bool isWindows)
        {
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            if (!isWindows)
            {
                return path[0] == '/';
            }

            if (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            {
                return true;
            }

            return path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);
        }

        private static string NormalizePathSegments(string path, bool isWindows)
        {
            if (!isWindows)
            {
                var isRooted = path.StartsWith('/');
                var segments = new List<string>();
                foreach (var part in path.Split('/'))
                {
                    if (part.Length == 0 || part == ".")
                    {
                        continue;
                    }

                    if (part == "..")
                    {
                        if (segments.Count > 0 && segments[^1] != "..")
                        {
                            segments.RemoveAt(segments.Count - 1);
                        }
                        else if (!isRooted)
                        {
                            segments.Add(part);
                        }
                    }
                    else
                    {
                        segments.Add(part);
                    }
                }

                if (isRooted)
                {
                    return "/" + string.Join('/', segments);
                }

                return segments.Count == 0 ? "." : string.Join('/', segments);
            }

            var normalized = path.Replace('/', '\\');
            var prefix = string.Empty;
            var rest = normalized;

            if (normalized.Length >= 3 && char.IsLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\')
            {
                prefix = normalized[..3];
                rest = normalized[3..];
            }
            else if (normalized.StartsWith(@"\\", StringComparison.Ordinal))
            {
                prefix = @"\\";
                rest = normalized[2..];
            }

            var winSegments = new List<string>();
            foreach (var part in rest.Split('\\'))
            {
                if (part.Length == 0 || part == ".")
                {
                    continue;
                }

                if (part == "..")
                {
                    if (winSegments.Count > 0 && winSegments[^1] != "..")
                    {
                        winSegments.RemoveAt(winSegments.Count - 1);
                    }
                    else if (string.IsNullOrEmpty(prefix))
                    {
                        winSegments.Add(part);
                    }
                }
                else
                {
                    winSegments.Add(part);
                }
            }

            if (!string.IsNullOrEmpty(prefix))
            {
                return prefix + string.Join('\\', winSegments);
            }

            return winSegments.Count == 0 ? "." : string.Join('\\', winSegments);
        }

        internal static string GetDirectoryName(string? path, bool isWindows)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return string.Empty;
            }

            var lastSlash = path.LastIndexOf('/');
            var lastBackslash = isWindows ? path.LastIndexOf('\\') : -1;
            var lastSep = Math.Max(lastSlash, lastBackslash);
            if (lastSep < 0)
            {
                return string.Empty;
            }

            if (lastSep == 0 && !isWindows)
            {
                return "/";
            }

            if (isWindows && lastSep == 2 && path.Length >= 3 && path[1] == ':')
            {
                return path[..3];
            }

            return path[..lastSep];
        }

        private static string GetFileName(string path, bool isWindows)
        {
            var trimmed = TrimTrailingSeparators(path, isWindows);
            var lastSlash = trimmed.LastIndexOf('/');
            var lastBackslash = isWindows ? trimmed.LastIndexOf('\\') : -1;
            var lastSep = Math.Max(lastSlash, lastBackslash);
            return lastSep < 0 ? trimmed : trimmed[(lastSep + 1)..];
        }

        private static string CombinePath(string directory, string child, bool isWindows)
        {
            var sep = isWindows ? '\\' : '/';
            var normalizedChild = isWindows
                ? child.Replace('/', '\\').TrimStart('\\')
                : child.Replace('\\', '/').TrimStart('/');

            var trimmedDir = TrimTrailingSeparators(directory, isWindows);
            if (string.IsNullOrEmpty(trimmedDir))
            {
                return normalizedChild;
            }

            return trimmedDir.EndsWith(sep)
                ? $"{trimmedDir}{normalizedChild}"
                : $"{trimmedDir}{sep}{normalizedChild}";
        }

        internal static string TrimTrailingSeparators(string path, bool isWindows)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            if (!isWindows)
            {
                var trimmed = path.TrimEnd('/');
                return trimmed.Length == 0 && path[0] == '/' ? "/" : trimmed;
            }

            if (path.Length == 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            {
                return $"{path[..2]}\\";
            }

            var winTrimmed = path.TrimEnd('/', '\\');
            if (winTrimmed.Length == 2 && winTrimmed[1] == ':')
            {
                return $"{winTrimmed}\\";
            }

            return winTrimmed;
        }

        private static bool ContainsDirectorySeparator(string path, bool isWindows) =>
            isWindows ? (path.Contains('/') || path.Contains('\\')) : path.Contains('/');
    }
}
