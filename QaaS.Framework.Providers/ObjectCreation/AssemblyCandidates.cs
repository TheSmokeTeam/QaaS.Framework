using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace QaaS.Framework.Providers.ObjectCreation;

internal static class AssemblyCandidates
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> RuntimeLibraries = GetRuntimeLibraries();

    // Metadata is fixed for a loaded assembly outside hot reload. Cache only
    // names. Which dependencies are present can change on every discovery.
    private static readonly ConditionalWeakTable<Assembly, References> Metadata = new();

    private sealed class References(Assembly assembly)
    {
        public string Name { get; } = assembly.GetName().Name!;
        public string[] Dependencies { get; } =
            assembly.GetReferencedAssemblies().Select(reference => reference.Name!).ToArray();
    }

    private static References Read(Assembly assembly) =>
        Metadata.GetValue(assembly, static candidate => new References(candidate));

    internal static Assembly[] Select(Type contract, Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(contract);
        ArgumentNullException.ThrowIfNull(assemblies);
        var owner = contract.Assembly;
        if (MetadataUpdater.IsSupported || !IsDefaultAssembly(owner) ||
            assemblies.Any(assembly => !IsDefaultAssembly(assembly)))
            return assemblies;

        var target = owner.GetName().Name!;
        if (RuntimeLibraries.Contains(target) || owner == typeof(object).Assembly)
            return assemblies;

        // A derived class may only reference the assembly with its base class.
        // Walk the reverse graph, including forwarders, without loading missing dependencies.
        var references = assemblies.Select(Read).ToArray();
        var known = references.Select(reference => reference.Name).ToHashSet(Names);
        var dependents = new Dictionary<string, List<string>>(Names);
        var pending = new Queue<string>();
        pending.Enqueue(target);
        foreach (var reference in references)
        {
            var name = reference.Name;
            foreach (var dependency in reference.Dependencies)
            {
                if (!known.Contains(dependency))
                {
                    // A dependency outside our snapshot could lead to the contract.
                    // The shared .NET runtime cannot depend on an application plug-in.
                    if (!RuntimeLibraries.Contains(dependency))
                        pending.Enqueue(name);
                    continue;
                }
                if (!dependents.TryGetValue(dependency, out var children))
                    dependents[dependency] = children = [];
                children.Add(name);
            }
        }

        var possible = new HashSet<string>(Names);
        while (pending.TryDequeue(out var name))
        {
            if (possible.Add(name) && dependents.TryGetValue(name, out var children))
                foreach (var child in children)
                    pending.Enqueue(child);
        }
        return assemblies.Where((_, index) => possible.Contains(references[index].Name)).ToArray();
    }

    private static bool IsDefaultAssembly(Assembly assembly) =>
        assembly.GetType() == typeof(object).Assembly.GetType() &&
        !assembly.IsDynamic && AssemblyLoadContext.GetLoadContext(assembly) == AssemblyLoadContext.Default;

    private static HashSet<string> GetRuntimeLibraries()
    {
        var libraries = new HashSet<string>(Names);
        var directory = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (string.IsNullOrEmpty(directory) || directory == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) ||
            AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is not string paths)
            return libraries;

        // The platform list also contains application assemblies. Only trust the runtime directory.
        foreach (var path in paths.Split(Path.PathSeparator))
            if (Path.GetDirectoryName(path) == directory)
                libraries.Add(Path.GetFileNameWithoutExtension(path));
        return libraries;
    }
}
