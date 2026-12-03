using System.Reflection;
using System.Runtime.Loader;

namespace NetAnything.CallHost;

/// <summary>Loads the library with its own dependencies, as resolved from its deps.json, apart from the host's.</summary>
internal sealed class Library : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    private Library(string path) : base("library-under-test") => _resolver = new AssemblyDependencyResolver(path);

    public Assembly Assembly { get; private set; } = null!;

    public static Library Load(string path)
    {
        var library = new Library(path);
        library.Assembly = library.LoadFromAssemblyPath(path);
        return library;
    }

    protected override Assembly? Load(AssemblyName name) =>
        _resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;

    protected override IntPtr LoadUnmanagedDll(string name) =>
        _resolver.ResolveUnmanagedDllToPath(name) is { } path ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;

    /// <summary>A public type by its full name; nested types use '+' as in reflection, or '.'.</summary>
    public Type? FindType(string name) =>
        Assembly.GetType(name) ?? Assembly.GetExportedTypes().FirstOrDefault(type => type.FullName?.Replace('+', '.') == name);
}
