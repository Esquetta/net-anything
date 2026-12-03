using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;

namespace NetAnything.CallHost;

/// <summary>
/// Loads the library with its own dependencies, apart from the host's: next to it as its deps.json resolves them,
/// from the shared frameworks of the runtime the host runs on (ASP.NET Core, Windows Desktop), or from the NuGet
/// package folder its deps.json names. A dependency found nowhere is recorded, so that a call cannot pass by
/// failing the same way before and after a change.
/// </summary>
internal sealed class Library : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;
    private readonly string[] _sharedFrameworks;
    private readonly Dictionary<string, string> _packageAssemblies;
    private readonly List<string> _unresolved = [];

    private Library(string path) : base("library-under-test")
    {
        _resolver = new AssemblyDependencyResolver(path);
        // The runtime directory is ...\shared\Microsoft.NETCore.App\<version>\; its siblings of the same version are the other frameworks.
        var runtime = RuntimeEnvironment.GetRuntimeDirectory().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var version = Path.GetFileName(runtime);
        var shared = Path.GetDirectoryName(Path.GetDirectoryName(runtime))!;
        _sharedFrameworks = [.. new[] { "Microsoft.AspNetCore.App", "Microsoft.WindowsDesktop.App" }
            .Select(framework => Path.Combine(shared, framework, version)).Where(Directory.Exists)];
        _packageAssemblies = PackageAssemblies(path);
        Resolving += (_, name) =>
        {
            // Looking for a satellite assembly that does not exist is how resources fall back to the neutral culture.
            if (name.Name?.EndsWith(".resources", StringComparison.OrdinalIgnoreCase) == true && !string.IsNullOrEmpty(name.CultureName))
            {
                return null;
            }

            lock (_unresolved)
            {
                _unresolved.Add(name.Name ?? name.FullName);
            }

            return null;
        };
    }

    public Assembly Assembly { get; private set; } = null!;

    public static Library Load(string path)
    {
        var library = new Library(path);
        library.Assembly = library.LoadFromAssemblyPath(path);
        return library;
    }

    /// <summary>Dependencies that could not be loaded since the last time this was asked.</summary>
    public IReadOnlyList<string> TakeUnresolved()
    {
        lock (_unresolved)
        {
            string[] missing = [.. _unresolved.Distinct()];
            _unresolved.Clear();
            return missing;
        }
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (_resolver.ResolveAssemblyToPath(name) is { } local)
        {
            return LoadFromAssemblyPath(local);
        }

        // The host's own runtime (Microsoft.NETCore.App) is found by the default context; these frameworks are not.
        foreach (var framework in _sharedFrameworks)
        {
            var candidate = Path.Combine(framework, name.Name + ".dll");
            if (File.Exists(candidate))
            {
                return LoadFromAssemblyPath(candidate);
            }
        }

        return name.Name is not null && _packageAssemblies.TryGetValue(name.Name, out var package) ? LoadFromAssemblyPath(package) : null;
    }

    protected override IntPtr LoadUnmanagedDll(string name) =>
        _resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;

    /// <summary>A public type by its full name; nested types use '+' as in reflection, or '.'.</summary>
    public Type? FindType(string name) =>
        Assembly.GetType(name) ?? Assembly.GetExportedTypes().FirstOrDefault(type => type.FullName?.Replace('+', '.') == name);

    // A class library's build does not copy its packages next to it; its deps.json says where they are in the NuGet
    // package folder (NUGET_PACKAGES, or ~/.nuget/packages).
    private static Dictionary<string, string> PackageAssemblies(string path)
    {
        var assemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var depsFile = Path.ChangeExtension(path, ".deps.json");
        if (!File.Exists(depsFile))
        {
            return assemblies;
        }

        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        using var deps = JsonDocument.Parse(File.ReadAllText(depsFile));
        if (!deps.RootElement.TryGetProperty("targets", out var targets) || !deps.RootElement.TryGetProperty("libraries", out var libraries))
        {
            return assemblies;
        }

        foreach (var target in targets.EnumerateObject())
        {
            foreach (var library in target.Value.EnumerateObject())
            {
                if (!library.Value.TryGetProperty("runtime", out var runtime)
                    || !libraries.TryGetProperty(library.Name, out var description)
                    || description.GetProperty("type").GetString() != "package"
                    || !description.TryGetProperty("path", out var packagePath))
                {
                    continue;
                }

                foreach (var asset in runtime.EnumerateObject())
                {
                    var file = Path.Combine(packages, packagePath.GetString()!, asset.Name);
                    if (File.Exists(file))
                    {
                        assemblies.TryAdd(Path.GetFileNameWithoutExtension(file), file);
                    }
                }
            }
        }

        return assemblies;
    }
}
