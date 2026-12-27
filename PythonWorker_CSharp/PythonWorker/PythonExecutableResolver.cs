using System.Runtime.InteropServices;

namespace PythonWorkerManager
{
    internal sealed class PythonResolutionEnvironment
    {
        public OSPlatform Platform { get; init; } = GetCurrentPlatform();
        public Func<string, string, string> GetFullPath { get; init; } = Path.GetFullPath;
        public Func<string, bool> FileExists { get; init; } = File.Exists;
        public Func<string, bool> DirectoryExists { get; init; } = Directory.Exists;
        public Func<string, bool> IsExecutable { get; init; } = HasUnixExecuteBit;
        public Func<string, string?> GetEnvironmentVariable { get; init; } = Environment.GetEnvironmentVariable;
        public string CurrentDirectory { get; init; } = Directory.GetCurrentDirectory();
        public string BaseDirectory { get; init; } = AppContext.BaseDirectory;

        public bool IsWindows => Platform == OSPlatform.Windows;

        internal bool IsExecutableFile(string path) => FileExists(path) && (IsWindows || IsExecutable(path));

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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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
        public static string Resolve(string? pythonExecutable = null, string? scriptPath = null,
            PythonResolutionEnvironment? environment = null)
        {
            var env = environment ?? new PythonResolutionEnvironment();
            bool windows = env.IsWindows;
            string[] names = windows ? ["python.exe", "python3.exe"] : ["python3", "python"];

            if (pythonExecutable is null)
            {
                foreach (string root in GetPythonRoots(scriptPath, env))
                {
                    if (ProbeDirectory(root, env, names) is { } found)
                        return found;
                }
            }
            else
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(pythonExecutable);

                // 显式路径只在指定位置查找，不在配置错误时换用其他环境。
                string path = env.GetFullPath(pythonExecutable, env.CurrentDirectory);
                if (env.DirectoryExists(path))
                    return ProbeDirectory(path, env, names) ?? throw Missing(pythonExecutable);

                bool exe = pythonExecutable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                if (IsExplicitPath(pythonExecutable, windows))
                {
                    if ((!windows || exe) && env.IsExecutableFile(path))
                        return path;
                    throw Missing(pythonExecutable);
                }

                names = [windows && !exe ? pythonExecutable + ".exe" : pythonExecutable];
            }

            foreach (string dir in GetSearchPath(env))
            {
                foreach (string name in names)
                {
                    var candidate = CombinePath(dir, name, windows);
                    if (env.IsExecutableFile(candidate))
                        return candidate;
                }
            }

            throw Missing(pythonExecutable ?? "python");
        }

        internal static bool IsExplicitPath(string value, bool isWindows) =>
            value.Contains('/') || (isWindows && (value.Contains('\\') || value.Contains(':')));

        private static FileNotFoundException Missing(string name) =>
            new($"找不到可执行的 Python 解释器“{name}”。请确认已安装 Python，或通过 pythonExecutable 参数 / VIRTUAL_ENV 指定路径。", name);

        private static string? ProbeDirectory(string root, PythonResolutionEnvironment env, string[] names)
        {
            var bin = CombinePath(root, env.IsWindows ? "Scripts" : "bin", env.IsWindows);
            foreach (var directory in new[] { bin, root })
            {
                foreach (var name in names)
                {
                    var file = CombinePath(directory, name, env.IsWindows);
                    if (env.IsExecutableFile(file))
                        return file;
                }
            }
            return null;
        }

        private static IEnumerable<string> GetPythonRoots(string? scriptPath, PythonResolutionEnvironment env)
        {
            if (env.GetEnvironmentVariable("VIRTUAL_ENV") is { Length: > 0 } active)
                yield return env.GetFullPath(active, env.CurrentDirectory);

            var scriptDir = scriptPath == null ? null : GetDirectoryName(env.GetFullPath(scriptPath, env.CurrentDirectory), env.IsWindows);
            var comparer = env.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            foreach (var root in new[] { scriptDir, env.CurrentDirectory, env.BaseDirectory }.Distinct(comparer))
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                yield return root;
                yield return CombinePath(root, ".venv", env.IsWindows);
                yield return CombinePath(root, "venv", env.IsWindows);
            }
        }

        private static IEnumerable<string> GetSearchPath(PythonResolutionEnvironment env)
        {
            var path = env.GetEnvironmentVariable("PATH") ?? "";
            foreach (var entry in path.Split(env.IsWindows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries))
            {
                var dir = env.IsWindows ? entry.Trim().Trim('"') : entry;
                if (string.IsNullOrWhiteSpace(dir)) continue;

                string fullDir;
                try
                {
                    fullDir = env.GetFullPath(dir, env.CurrentDirectory);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }
                yield return fullDir;
            }

            if (env.IsWindows) yield break;
            if (env.Platform == OSPlatform.OSX)
            {
                yield return "/opt/homebrew/bin";
                yield return "/Library/Frameworks/Python.framework/Versions/Current/bin";
            }
            yield return "/usr/local/bin";
            yield return "/usr/bin";
            yield return "/bin";
        }

        internal static string GetDirectoryName(string path, bool isWindows)
        {
            int index = isWindows ? path.LastIndexOfAny(['/', '\\']) : path.LastIndexOf('/');
            if (index < 0) return string.Empty;
            if (index == 0 || (isWindows && index == 2 && path[1] == ':'))
                return path[..(index + 1)];
            return path[..index];
        }

        private static string CombinePath(string directory, string child, bool isWindows)
        {
            char separator = isWindows ? '\\' : '/';
            var root = TrimTrailingSeparators(directory, isWindows);
            return root.EndsWith(separator) ? root + child : root + separator + child;
        }

        internal static string TrimTrailingSeparators(string path, bool isWindows)
        {
            var trimmed = isWindows ? path.TrimEnd('/', '\\') : path.TrimEnd('/');
            if (!isWindows && trimmed.Length == 0 && path.Length > 0) return "/";
            if (isWindows && trimmed.Length == 2 && trimmed[1] == ':') return trimmed + @"\";
            return trimmed;
        }
    }
}
