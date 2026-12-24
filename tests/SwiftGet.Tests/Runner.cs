using System.Diagnostics;
using System.Reflection;

namespace SwiftGet.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute;

public sealed class AssertException(string message) : Exception(message);

/// <summary>The test needs a tool this machine does not have (e.g. Python for the FTP server).</summary>
public sealed class SkipException(string message) : Exception(message);

public static class Assert
{
    public static void True(bool cond, string what = "condition")
    {
        if (!cond) throw new AssertException("Expected true: " + what);
    }

    public static void False(bool cond, string what = "condition") => True(!cond, "not " + what);

    public static void Equal<T>(T expected, T actual, string what = "value")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new AssertException($"{what}: expected <{expected}> but got <{actual}>");
    }

    public static void Bytes(byte[] expected, byte[] actual, string what = "file content")
    {
        if (expected.Length != actual.Length) throw new AssertException($"{what}: length {actual.Length}, expected {expected.Length}");
        for (int i = 0; i < expected.Length; i++)
            if (expected[i] != actual[i]) throw new AssertException($"{what}: differs at byte {i}");
    }

    public static T Throws<T>(Action a) where T : Exception
    {
        try { a(); }
        catch (T e) { return e; }
        catch (Exception e) { throw new AssertException($"Expected {typeof(T).Name}, got {e.GetType().Name}: {e.Message}"); }
        throw new AssertException($"Expected {typeof(T).Name}, nothing was thrown");
    }

    public static async Task<T> ThrowsAsync<T>(Func<Task> a) where T : Exception
    {
        try { await a(); }
        catch (T e) { return e; }
        catch (Exception e) { throw new AssertException($"Expected {typeof(T).Name}, got {e.GetType().Name}: {e.Message}"); }
        throw new AssertException($"Expected {typeof(T).Name}, nothing was thrown");
    }

    /// <summary>Waits until <paramref name="cond"/> holds, failing after <paramref name="seconds"/>.</summary>
    public static async Task Eventually(Func<bool> cond, string what, double seconds = 20, Action? poll = null)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.Elapsed.TotalSeconds > seconds) throw new AssertException("Timed out waiting for: " + what);
            poll?.Invoke();
            await Task.Delay(25);
        }
    }
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var tests = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<TestAttribute>() is not null)
            .Select(m => (Name: m.DeclaringType!.Name + "." + m.Name, Method: m))
            .Where(t => args.Length == 0 || args.Any(a => t.Name.Contains(a, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(t => t.Name)
            .ToList();

        int failed = 0, skipped = 0;
        var total = Stopwatch.StartNew();
        foreach (var (name, method) in tests)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var result = method.Invoke(null, null);
                if (result is Task task)
                {
                    var done = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(90)));
                    if (done != task) throw new AssertException("Test took longer than 90 s");
                    await task;
                }
                Console.WriteLine($"  ok    {name}  ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception e) when ((e is TargetInvocationException { InnerException: SkipException } ? e.InnerException : e) is SkipException skip)
            {
                skipped++;
                Console.WriteLine($"  skip  {name}  ({skip.Message})");
            }
            catch (Exception e)
            {
                if (e is TargetInvocationException { InnerException: { } inner }) e = inner;
                failed++;
                Console.WriteLine($"  FAIL  {name}  ({sw.ElapsedMilliseconds} ms)\n        {e.GetType().Name}: {e.Message}");
                if (e is not AssertException) Console.WriteLine(e.StackTrace);
            }
        }
        Console.WriteLine($"\n{tests.Count - failed - skipped} passed, {failed} failed, {skipped} skipped, {tests.Count} total in {total.Elapsed.TotalSeconds:0.0} s");
        return failed == 0 ? 0 : 1;
    }
}

/// <summary>A temporary folder that is removed afterwards.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "swiftget-test-" + Guid.NewGuid().ToString("N")[..8]);
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}
