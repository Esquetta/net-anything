using System.Reflection;

namespace NetAnything.CallHost;

/// <summary>The library's public API, one line per member, written the way a step names it.</summary>
internal static class Api
{
    public static IEnumerable<string> Describe(Library library)
    {
        foreach (var type in library.Assembly.GetExportedTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            var name = type.FullName!.Replace('+', '.');
            if (!type.IsAbstract && !type.IsInterface)
            {
                foreach (var constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
                {
                    yield return $"new     {name}({Parameters(constructor)})";
                }
            }

            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(method => !method.IsSpecialName).OrderBy(method => method.Name, StringComparer.Ordinal))
            {
                var generic = method.ContainsGenericParameters ? "  (generic: cannot be called)" : "";
                yield return method.IsStatic
                    ? $"call    {name}.{method.Name}({Parameters(method)}) : {Calls.TypeName(method.ReturnType)}{generic}"
                    : $"on      {name}: {method.Name}({Parameters(method)}) : {Calls.TypeName(method.ReturnType)}{generic}";
            }

            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(property => property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0))
            {
                yield return property.GetMethod!.IsStatic
                    ? $"call    {name}.{property.Name} : {Calls.TypeName(property.PropertyType)}"
                    : $"on      {name}: {property.Name} : {Calls.TypeName(property.PropertyType)}";
            }
        }
    }

    private static string Parameters(MethodBase member) =>
        string.Join(", ", member.GetParameters().Select(parameter =>
            $"{(parameter.IsOut ? "out " : parameter.ParameterType.IsByRef ? "ref " : "")}{Calls.TypeName(parameter.ParameterType)} {parameter.Name}"));
}
