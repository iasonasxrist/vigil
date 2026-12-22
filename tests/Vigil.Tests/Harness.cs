using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Vigil.Tests;

public sealed class TestFailed(string message) : Exception(message);

public static class Check
{
    public static void Equal<T>(T expected, T actual, [CallerArgumentExpression(nameof(actual))] string what = "")
    {
        if (!Same(expected, actual)) throw new TestFailed($"{what}\n      expected: {Show(expected)}\n      actual:   {Show(actual)}");
    }

    public static void True(bool condition, [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        if (!condition) throw new TestFailed($"expected true: {what}");
    }

    public static void False(bool condition, [CallerArgumentExpression(nameof(condition))] string what = "")
    {
        if (condition) throw new TestFailed($"expected false: {what}");
    }

    public static void Null(object? value, [CallerArgumentExpression(nameof(value))] string what = "")
    {
        if (value is not null) throw new TestFailed($"expected null: {what}, but it was {Show(value)}");
    }

    public static T NotNull<T>(T? value, [CallerArgumentExpression(nameof(value))] string what = "") where T : class =>
        value ?? throw new TestFailed($"expected a value: {what}");

    private static bool Same(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is string || b is string) return a.Equals(b);
        if (a is IEnumerable ea && b is IEnumerable eb) return ea.Cast<object?>().SequenceEqual(eb.Cast<object?>(), new Comparer());
        return a.Equals(b);
    }

    private sealed class Comparer : IEqualityComparer<object?>
    {
        public new bool Equals(object? x, object? y) => Same(x, y);
        public int GetHashCode(object? obj) => 0;
    }

    private static string Show(object? v) => v switch
    {
        null => "null",
        string s => $"\"{s}\"",
        IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Show)) + "]",
        _ => v.ToString() ?? "",
    };
}

public static class Program
{
    public static int Main(string[] args)
    {
        var filter = args.FirstOrDefault();
        var tests = Assembly.GetExecutingAssembly().GetTypes()
            .Where(t => t.Name.EndsWith("Tests", StringComparison.Ordinal) && t.IsClass)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(m => m.GetParameters().Length == 0)
                .Select(m => (Name: $"{t.Name}.{m.Name}", Method: m)))
            .Where(t => filter is null || t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var failed = 0;
        foreach (var (name, method) in tests)
        {
            try
            {
                if (method.Invoke(null, null) is Task task) task.GetAwaiter().GetResult();
                Console.WriteLine($"  ok    {name}");
            }
            catch (Exception e)
            {
                failed++;
                var cause = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
                Console.WriteLine($"  FAIL  {name}\n      {(cause is TestFailed ? cause.Message : cause.ToString())}");
            }
        }
        Console.WriteLine(failed == 0 ? $"\n{tests.Count} tests passed." : $"\n{failed} of {tests.Count} tests failed.");
        return failed == 0 ? 0 : 1;
    }
}
