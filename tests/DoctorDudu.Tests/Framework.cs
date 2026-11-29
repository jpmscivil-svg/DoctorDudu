using System.Diagnostics;
using System.Reflection;

namespace DoctorDudu.Tests;

/// <summary>Marks a test. Gate names the release gate the test contributes evidence to (e.g. "G1", "E1-sim").</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute(string gate = "G1") : Attribute
{
    public string Gate { get; } = gate;
}

public sealed class CheckFailedException(string message) : Exception(message);

/// <summary>Thrown by a test that cannot run here (e.g. needs Windows or a real shell): reported as SKIP, never as PASS.</summary>
public sealed class SkipException(string why) : Exception(why);

public static class Check
{
    public static void True(bool condition, string what = "condition")
    {
        if (!condition) throw new CheckFailedException($"Expected true: {what}");
    }

    public static void False(bool condition, string what = "condition") => True(!condition, "not " + what);

    public static void Equal<T>(T expected, T actual, string what = "value")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckFailedException($"{what}: expected <{expected}> but was <{actual}>");
    }

    public static T NotNull<T>(T? value, string what = "value") where T : class =>
        value ?? throw new CheckFailedException($"{what} was null");

    public static TException Throws<TException>(Action action, string what = "action") where TException : Exception
    {
        try { action(); }
        catch (TException ex) { return ex; }
        catch (Exception ex) { throw new CheckFailedException($"{what}: expected {typeof(TException).Name} but got {ex.GetType().Name}: {ex.Message}"); }
        throw new CheckFailedException($"{what}: expected {typeof(TException).Name} but nothing was thrown");
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string what = "action") where TException : Exception
    {
        try { await action(); }
        catch (TException ex) { return ex; }
        catch (Exception ex) { throw new CheckFailedException($"{what}: expected {typeof(TException).Name} but got {ex.GetType().Name}: {ex.Message}"); }
        throw new CheckFailedException($"{what}: expected {typeof(TException).Name} but nothing was thrown");
    }

    public static void Contains(string needle, string haystack, string what = "text")
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new CheckFailedException($"{what}: expected to contain \"{needle}\"");
    }

    public static void DoesNotContain(string needle, string haystack, string what = "text")
    {
        if (haystack.Contains(needle, StringComparison.Ordinal))
            throw new CheckFailedException($"{what}: must not contain \"{needle}\"");
    }
}

public static class Runner
{
    public static async Task<int> Main(string[] args)
    {
        // Helper mode for the L1 crash test: hold an owned adb until killed.
        if (args.Length == 3 && args[0] == "--hold-adb") return WindowsAdbTests.HoldAdb(args[1], int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture));
        // Helper modes for the L4 crash and disk-full tests (a separate, killable Doctor Dudu process).
        if (args.Length == 4 && args[0] == "--l4-crash") return await CrashTests.CrashChild(args[1], args[2], args[3]);
        if (args.Length == 4 && args[0] == "--l4-diskfull") return await CrashTests.DiskFullChild(args[1], args[2], args[3]);
        var filter = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));
        var tests = typeof(Runner).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => (Method: m, Attr: m.GetCustomAttribute<TestAttribute>()))
            .Where(x => x.Attr is not null)
            .Select(x => (x.Method, Gate: x.Attr!.Gate, Name: $"{x.Method.DeclaringType!.Name}.{x.Method.Name}"))
            .Where(x => filter is null || x.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Name, StringComparer.Ordinal)
            .ToList();

        var failed = new List<string>();
        var skipped = new List<string>();
        var watch = Stopwatch.StartNew();
        foreach (var (method, gate, name) in tests)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var target = method.IsStatic ? null : Activator.CreateInstance(method.DeclaringType!);
                var result = method.Invoke(target, null);
                if (result is Task task)
                {
                    var finished = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
                    if (finished != task) throw new CheckFailedException("Timed out after 30 s");
                    await task;
                }
                Console.WriteLine($"PASS  [{gate}] {name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception ex) when ((ex is TargetInvocationException { InnerException: SkipException } ? ex.InnerException : ex) is SkipException skip)
            {
                skipped.Add(name);
                Console.WriteLine($"SKIP  [{gate}] {name}: {skip.Message}");
            }
            catch (Exception ex)
            {
                var inner = ex is TargetInvocationException { InnerException: { } ie } ? ie : ex;
                failed.Add(name);
                Console.WriteLine($"FAIL  [{gate}] {name}: {inner.GetType().Name}: {inner.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"{tests.Count - failed.Count - skipped.Count} passed, {failed.Count} failed, {skipped.Count} skipped, {tests.Count} total in {watch.Elapsed.TotalSeconds:F1} s");
        foreach (var g in tests.GroupBy(t => t.Gate).OrderBy(g => g.Key, StringComparer.Ordinal))
            Console.WriteLine($"  gate {g.Key}: {g.Count(t => !failed.Contains(t.Name) && !skipped.Contains(t.Name))}/{g.Count()} passed" +
                              (g.Count(t => skipped.Contains(t.Name)) is > 0 and var k ? $", {k} skipped" : ""));
        return failed.Count == 0 ? 0 : 1;
    }
}
