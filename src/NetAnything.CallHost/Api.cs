using System.Reflection;
using System.Runtime.CompilerServices;

namespace NetAnything.CallHost;

/// <summary>The library's public API, one line per member, written the way a step names it.</summary>
internal static class Api
{
    private const BindingFlags Declared = BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>
    /// Every public member, or with <paramref name="codeOnly"/> only those a step can reach and that hold code of the
    /// library's own: no abstract or generic method, nothing the compiler wrote (a record's Equals, an automatic
    /// property), and no instance property, which is read whenever its object is the result of a call.
    /// </summary>
    public static IEnumerable<(string Type, string Line)> Describe(Library library, bool codeOnly = false) =>
        library.Assembly.GetExportedTypes().OrderBy(type => type.FullName, StringComparer.Ordinal)
            .SelectMany(type => Members(type, codeOnly).Select(line => (type.FullName!.Replace('+', '.'), line)));

    private static IEnumerable<string> Members(Type type, bool codeOnly)
    {
        if (!type.IsAbstract && !type.IsInterface)
        {
            foreach (var constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance).Where(constructor => !codeOnly || !Generated(constructor)))
            {
                yield return Line(constructor);
            }
        }

        foreach (var method in type.GetMethods(Declared).Where(method => !method.IsSpecialName).OrderBy(method => method.Name, StringComparer.Ordinal))
        {
            if (!codeOnly)
            {
                yield return Line(method) + (method.ContainsGenericParameters ? "  (generic: cannot be called)" : "");
            }
            else if (!method.IsAbstract && !method.IsGenericMethodDefinition && !Generated(method))
            {
                yield return Line(method);
            }
        }

        foreach (var property in type.GetProperties(Declared).Where(property => property.GetMethod is { IsPublic: true } && property.GetIndexParameters().Length == 0))
        {
            if (!codeOnly || (property.GetMethod!.IsStatic && !Generated(property.GetMethod)))
            {
                yield return Line(property);
            }
        }
    }

    /// <summary>The line of the member a step called, as <see cref="Describe"/> writes it.</summary>
    public static string Called(MethodBase member)
    {
        // A member of List<int> is listed once, under List<T>.
        if (member.DeclaringType is { IsConstructedGenericType: true } constructed)
        {
            member = constructed.GetGenericTypeDefinition().GetMembers(Declared).OfType<MethodBase>().FirstOrDefault(member.HasSameMetadataDefinitionAs) ?? member;
        }

        return member is MethodInfo { IsSpecialName: true } accessor && member.DeclaringType!.GetProperties(Declared).FirstOrDefault(property => property.GetMethod == accessor) is { } read
            ? Line(read)
            : Line(member);
    }

    private static string Line(MemberInfo member)
    {
        var name = member.DeclaringType!.FullName!.Replace('+', '.');
        return member switch
        {
            ConstructorInfo constructor => $"new     {name}({Parameters(constructor)})",
            MethodInfo { IsStatic: true } method => $"call    {name}.{method.Name}({Parameters(method)}) : {Calls.TypeName(method.ReturnType)}",
            MethodInfo method => $"on      {name}: {method.Name}({Parameters(method)}) : {Calls.TypeName(method.ReturnType)}",
            PropertyInfo { GetMethod.IsStatic: true } property => $"call    {name}.{property.Name} : {Calls.TypeName(property.PropertyType)}",
            PropertyInfo property => $"on      {name}: {property.Name} : {Calls.TypeName(property.PropertyType)}",
            _ => throw new ArgumentException($"not a callable member: {member}"),
        };
    }

    private static bool Generated(MemberInfo member) => member.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);

    private static string Parameters(MethodBase member) =>
        string.Join(", ", member.GetParameters().Select(parameter =>
            $"{(parameter.IsOut ? "out " : parameter.ParameterType.IsByRef ? "ref " : "")}{Calls.TypeName(parameter.ParameterType)} {parameter.Name}"));
}
