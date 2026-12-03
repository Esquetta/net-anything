using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetAnything.CallHost;

/// <summary>One call as the tool sends it: a constructor (<see cref="New"/>) or a method (<see cref="Call"/>), static or <see cref="On"/> a saved object.</summary>
internal sealed record CallStep(
    string Id,
    string? New = null,
    string? Call = null,
    string? On = null,
    JsonElement[]? Args = null,
    string? Save = null,
    string[]? Signature = null,
    string? Culture = null);

/// <summary>What the call did, as the lines the tool compares; <see cref="Error"/> when it could not be made at all.</summary>
internal sealed record CallReply(string Id, string[] Lines, string? Error = null);

/// <summary>Makes calls into the library, keeping saved objects between them.</summary>
internal sealed class Calls(Library library, StringWriter printed, StringWriter printedErrors)
{
    public static readonly JsonSerializerOptions ProtocolJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private const int MaxItems = 1000;

    private static readonly JsonSerializerOptions ResultJson = new()
    {
        WriteIndented = true,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        MaxDepth = 32,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly JsonSerializerOptions ArgumentJson = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Dictionary<string, object?> _saved = [];

    public CallReply Run(CallStep step)
    {
        printed.GetStringBuilder().Clear();
        printedErrors.GetStringBuilder().Clear();
        var culture = step.Culture is null ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(step.Culture);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        try
        {
            var lines = new List<string>();
            var (member, target, arguments) = Resolve(step);
            object? result;
            try
            {
                result = member is ConstructorInfo constructor ? constructor.Invoke(arguments) : ((MethodInfo)member).Invoke(target, arguments);
                result = Await(member, result);
            }
            catch (Exception thrown)
            {
                lines.Add($"exception-type: {Unwrap(thrown).GetType().Name}");
                lines.AddRange(Printed());
                return new CallReply(step.Id, [.. lines]);
            }

            if (member is ConstructorInfo)
            {
                lines.Add($"created: {member.DeclaringType!.FullName}");
            }
            else if (ReturnsSomething((MethodInfo)member))
            {
                lines.AddRange(Render(result).Select(line => "result: " + line));
            }

            var parameters = member is MethodBase method ? method.GetParameters() : [];
            for (var index = 0; index < parameters.Length; index++)
            {
                if (parameters[index].ParameterType.IsByRef)
                {
                    lines.Add($"{(parameters[index].IsOut ? "out" : "ref")} {parameters[index].Name}: {string.Join(" ", Render(arguments[index]).Select(line => line.Trim()))}");
                }
            }

            lines.AddRange(Printed());
            if (step.Save is not null)
            {
                _saved[step.Save] = result;
            }

            return new CallReply(step.Id, [.. lines]);
        }
        catch (CallException problem)
        {
            return new CallReply(step.Id, [], problem.Message);
        }
    }

    private IEnumerable<string> Printed() =>
        Lines(printed.ToString()).Select(line => "stdout: " + line).Concat(Lines(printedErrors.ToString()).Select(line => "stderr: " + line));

    private static IEnumerable<string> Lines(string text) =>
        text.Length == 0 ? [] : text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');

    private static Exception Unwrap(Exception thrown) => thrown switch
    {
        TargetInvocationException { InnerException: { } inner } => Unwrap(inner),
        AggregateException { InnerExceptions.Count: 1 } aggregate => Unwrap(aggregate.InnerExceptions[0]),
        _ => thrown,
    };

    private static bool ReturnsSomething(MethodInfo method) =>
        method.ReturnType != typeof(void) && method.ReturnType != typeof(Task) && method.ReturnType != typeof(ValueTask);

    // An async method's result is what its task completes with.
    private static object? Await(MemberInfo member, object? result)
    {
        if (result is ValueTask valueTask)
        {
            valueTask.AsTask().GetAwaiter().GetResult();
            return null;
        }

        if (result is not null && result.GetType() is { IsGenericType: true } type && type.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            result = type.GetMethod("AsTask")!.Invoke(result, null);
        }

        if (result is Task task)
        {
            task.GetAwaiter().GetResult();
            var declared = member is MethodInfo method ? method.ReturnType : null;
            var isGeneric = declared is { IsGenericType: true } && (declared.GetGenericTypeDefinition() == typeof(Task<>) || declared.GetGenericTypeDefinition() == typeof(ValueTask<>));
            return isGeneric ? task.GetType().GetProperty("Result")!.GetValue(task) : null;
        }

        return result;
    }

    /// <summary>The value as indented JSON lines.</summary>
    private static IEnumerable<string> Render(object? value)
    {
        string json;
        var more = 0;
        try
        {
            if (value is IEnumerable sequence and not string and not IDictionary)
            {
                var items = new List<object?>();
                foreach (var item in sequence)
                {
                    if (items.Count < MaxItems)
                    {
                        items.Add(item);
                    }
                    else
                    {
                        more++;
                    }
                }

                value = items;
            }

            json = value is null ? "null" : JsonSerializer.Serialize(value, value.GetType(), ResultJson);
            // An object with no public properties says nothing as JSON; its own text is what it shows.
            if (json == "{}" && value!.GetType().GetMethod(nameof(ToString), Type.EmptyTypes)!.DeclaringType != typeof(object))
            {
                json = JsonSerializer.Serialize(value.ToString(), ResultJson);
            }
        }
        catch (Exception error) when (error is NotSupportedException or JsonException or InvalidOperationException or ArgumentException)
        {
            json = JsonSerializer.Serialize($"<not serializable: {value}>", ResultJson);
        }

        var lines = json.ReplaceLineEndings("\n").Split('\n').ToList();
        if (more > 0)
        {
            lines.Add($"... and {more} more");
        }

        return lines;
    }

    private (MemberInfo Member, object? Target, object?[] Arguments) Resolve(CallStep step)
    {
        var args = step.Args ?? [];
        Type type;
        object? target = null;
        IEnumerable<MethodBase> candidates;
        string described;
        if (step.New is not null)
        {
            type = library.FindType(step.New) ?? throw new CallException($"no public type '{step.New}' in the library");
            candidates = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            described = $"new {step.New}";
        }
        else if (step.On is not null)
        {
            if (!_saved.TryGetValue(step.On, out target) || target is null)
            {
                throw new CallException($"no saved object '{step.On}'; an earlier step must save one");
            }

            type = target.GetType();
            candidates = type.GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(method => method.Name == step.Call);
            described = $"{step.On}.{step.Call}";
            // A property is called by its name.
            if (!candidates.Any() && args.Length == 0 && type.GetProperty(step.Call!, BindingFlags.Public | BindingFlags.Instance)?.GetMethod is { } getter)
            {
                candidates = [getter];
            }
        }
        else
        {
            var split = step.Call!.LastIndexOf('.');
            if (split <= 0)
            {
                throw new CallException($"'{step.Call}' must name a type and a static method, as Namespace.Type.Method");
            }

            var typeName = step.Call[..split];
            var methodName = step.Call[(split + 1)..];
            type = library.FindType(typeName) ?? throw new CallException($"no public type '{typeName}' in the library");
            candidates = type.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(method => method.Name == methodName);
            if (!candidates.Any() && args.Length == 0 && type.GetProperty(methodName, BindingFlags.Public | BindingFlags.Static)?.GetMethod is { } getter)
            {
                candidates = [getter];
            }

            described = step.Call;
        }

        var all = candidates.Where(candidate => !candidate.ContainsGenericParameters).ToList();
        if (all.Count == 0)
        {
            throw new CallException($"{described}: no public, non-generic member of that name");
        }

        var shaped = all.Where(candidate => candidate.GetParameters().Length == args.Length
            && (step.Signature is null || Matches(candidate.GetParameters(), step.Signature))).ToList();
        var fitting = new List<(MethodBase Member, object?[] Arguments)>();
        foreach (var candidate in shaped)
        {
            if (TryConvert(candidate.GetParameters(), args, out var converted))
            {
                fitting.Add((candidate, converted));
            }
        }

        return fitting.Count switch
        {
            1 => (fitting[0].Member, target, fitting[0].Arguments),
            0 => throw new CallException($"{described}: no overload takes these arguments. Candidates: {string.Join("; ", all.Select(Describe))}"),
            _ => throw new CallException($"{described}: these arguments fit more than one overload; add a signature. Candidates: {string.Join("; ", fitting.Select(fit => Describe(fit.Member)))}"),
        };
    }

    private bool TryConvert(ParameterInfo[] parameters, JsonElement[] args, out object?[] converted)
    {
        converted = new object?[parameters.Length];
        for (var index = 0; index < parameters.Length; index++)
        {
            var parameter = parameters[index];
            var type = parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType()! : parameter.ParameterType;
            var arg = args[index];
            if (parameter.IsOut && !parameter.IsIn)
            {
                // Nothing goes in; what comes out is compared.
                continue;
            }

            if (arg.ValueKind == JsonValueKind.Object && arg.TryGetProperty("$saved", out var saved))
            {
                if (!_saved.TryGetValue(saved.GetString() ?? "", out var value) || (value is not null && !type.IsInstanceOfType(value)))
                {
                    return false;
                }

                converted[index] = value;
                continue;
            }

            try
            {
                converted[index] = JsonSerializer.Deserialize(arg.GetRawText(), type, ArgumentJson);
            }
            catch (Exception error) when (error is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                return false;
            }
        }

        return true;
    }

    private static readonly Dictionary<string, Type> Aliases = new()
    {
        ["string"] = typeof(string), ["int"] = typeof(int), ["long"] = typeof(long), ["short"] = typeof(short),
        ["byte"] = typeof(byte), ["bool"] = typeof(bool), ["double"] = typeof(double), ["float"] = typeof(float),
        ["decimal"] = typeof(decimal), ["char"] = typeof(char), ["object"] = typeof(object), ["void"] = typeof(void),
    };

    private static bool Matches(ParameterInfo[] parameters, string[] signature) =>
        parameters.Length == signature.Length && parameters.Zip(signature).All(pair =>
        {
            var type = pair.First.ParameterType.IsByRef ? pair.First.ParameterType.GetElementType()! : pair.First.ParameterType;
            return (Aliases.TryGetValue(pair.Second, out var alias) && alias == type) || type.Name == pair.Second || type.FullName == pair.Second;
        });

    internal static string Describe(MethodBase member) =>
        $"{(member is ConstructorInfo ? "new " + member.DeclaringType!.Name : member.Name)}({string.Join(", ", member.GetParameters().Select(parameter => $"{(parameter.IsOut ? "out " : parameter.ParameterType.IsByRef ? "ref " : "")}{TypeName(parameter.ParameterType)} {parameter.Name}"))})";

    internal static string TypeName(Type type)
    {
        if (type.IsByRef)
        {
            type = type.GetElementType()!;
        }

        var alias = Aliases.FirstOrDefault(pair => pair.Value == type).Key;
        if (alias is not null)
        {
            return alias;
        }

        return type.IsGenericType
            ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(", ", type.GetGenericArguments().Select(TypeName))}>"
            : type.Name;
    }
}

internal sealed class CallException(string message) : Exception(message);
