using System.Globalization;

namespace Shop.Lib;

/// <summary>Planted wrong behaviours, chosen by NETANYTHING_FIXTURE_VARIANT when a call is made.</summary>
internal static class Variant
{
    public static string Current => Environment.GetEnvironmentVariable("NETANYTHING_FIXTURE_VARIANT") ?? "";
}

public enum Size { Small, Large }

public sealed record Stamp(Guid Id, DateTimeOffset At, Size Size);

public static class Text
{
    public static string Slug(string title) =>
        string.Join(Variant.Current == "lib-result" ? "_" : "-", title.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    // Culture-sensitive on purpose: "i".ToUpper() is "I" in most cultures and "İ" in Turkish.
    public static string Upper(string text) => text.ToUpper(CultureInfo.CurrentCulture);

    public static Stamp NewStamp(Size size) => new(Guid.NewGuid(), DateTimeOffset.Now, size);

    public static int Divide(int a, int b) =>
        Variant.Current == "lib-exception" && b == 0 ? throw new ArgumentException("b must not be zero") : a / b;

    public static bool TryParse(string text, out int value) => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

    public static string Price(decimal amount) => amount.ToString("C", CultureInfo.CurrentCulture);

    public static IEnumerable<int> Range(int count) =>
        Enumerable.Range(0, count).Select(item => Variant.Current == "lib-tail" && item == 1200 ? -1 : item);

    // A value with public fields only.
    public static Point Origin() => new() { X = 0, Y = Variant.Current == "lib-field" ? 1 : 0 };

    // A result whose property throws when it is read.
    public static Fragile Fragile() => new();

    // A sequence that fails while it is being read, after the call has returned.
    public static IEnumerable<int> Lazy()
    {
        yield return 1;
        throw Variant.Current == "lib-lazy" ? new ArgumentException("lazy") : new InvalidOperationException("lazy");
    }

    // Writes past Console.Out, straight to the process's standard output.
    public static void Raw()
    {
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(System.Text.Encoding.UTF8.GetBytes("raw line\n"));
        stdout.Flush();
    }

    public static void Hang() => Thread.Sleep(Timeout.Infinite);

    public static string ReadInput() => Console.ReadLine() ?? "<end of input>";

    public static string Pick(Size size = Size.Large) => size.ToString();

    public static string Where(Point point) => $"{point.X},{point.Y}";

    // A long sequence whose item 1100 cannot be written as JSON.
    public static IEnumerable<object> Mixed() => Enumerable.Range(0, 1200).Select(item => item == 1100 ? typeof(Cart) : (object)item);

    public static void Partial()
    {
        using var stdout = Console.OpenStandardOutput();
        stdout.Write(System.Text.Encoding.UTF8.GetBytes("no line end"));
        stdout.Flush();
    }

    public static async Task<int> CountWordsAsync(string text)
    {
        await Task.Delay(10);
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    public static void Shout(string text) => Console.WriteLine(text.ToUpperInvariant() + "!");

    public static int RuntimeMajor => Environment.Version.Major;

    public static string Greet(string name, string greeting = "Hello") => $"{greeting}, {name}";

    public static string Kind(int count) => $"int {count}";

    public static string Kind(int? count) => $"nullable {count}";

    public static Graph<int> NewGraph() => new();

    // Takes whatever JSON the caller has and keeps it, as a library does with a tool's arguments.
    public static Plan PlanFrom(object arguments) =>
        new() { Arguments = System.Text.Json.JsonSerializer.SerializeToElement(arguments), Confirmed = true };
}

public sealed class Plan
{
    public System.Text.Json.JsonElement Arguments { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Confirmed { get; init; }
}

// A type nested in a generic one: generic itself, with no mark of that in its name.
public sealed class Graph<T>
{
    public sealed class Node
    {
        public int Number { get; init; }
    }

    private int _nodes;

    public Node Add(T value) => new() { Number = ++_nodes };

    public static Graph<T> Empty() => new();
}

public struct Point
{
    public int X;
    public int Y;
}

public sealed class Fragile
{
    public string Name => "fragile";

    public int Broken => throw new InvalidOperationException("read me and I fail");
}

public sealed class Cart(string owner)
{
    private readonly Dictionary<string, int> _items = [];

    public string Owner { get; } = owner;

    public IReadOnlyDictionary<string, int> Items => _items;

    public int Count => _items.Values.Sum();

    public void Add(string item, int count) => _items[item] = _items.GetValueOrDefault(item) + (Variant.Current == "lib-state" ? count * 2 : count);

    public void Add(string item) => Add(item, 1);

    public void Remove(string item)
    {
        if (!_items.Remove(item))
        {
            throw new KeyNotFoundException(item);
        }
    }

    public static Cart Merge(Cart first, Cart second)
    {
        var merged = new Cart(first.Owner);
        foreach (var (item, count) in first._items.Concat(second._items))
        {
            merged.Add(item, count);
        }

        return merged;
    }
}
