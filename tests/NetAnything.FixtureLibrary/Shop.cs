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

    public static IEnumerable<int> Range(int count) => Enumerable.Range(0, count);

    public static async Task<int> CountWordsAsync(string text)
    {
        await Task.Delay(10);
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }

    public static void Shout(string text) => Console.WriteLine(text.ToUpperInvariant() + "!");

    public static int RuntimeMajor => Environment.Version.Major;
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
