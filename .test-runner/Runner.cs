using System.Reflection;
using System.Text.Json;
using Xunit.Abstractions;
using Xunit.Sdk;

var testAssemblyPath = Path.GetFullPath(args[0]);
var resultsPath = Path.GetFullPath(args[1]);
Directory.CreateDirectory(Path.GetDirectoryName(resultsPath)!);
var assemblyName = AssemblyName.GetAssemblyName(testAssemblyPath);

var sink = new RecordingMessageSink(resultsPath);
var framework = new XunitTestFramework(new NullDiagnosticSink());
var executor = framework.GetExecutor(assemblyName);

var discoveryOptions = new SimpleFrameworkOptions();
discoveryOptions.SetValue("preEnumerateTheories", true);
var executionOptions = new SimpleFrameworkOptions();

try
{
    executor.RunAll(sink, discoveryOptions, executionOptions);
    if (!sink.Finished.Wait(TimeSpan.FromMinutes(10)))
    {
        Console.Error.WriteLine("RUNNER ERROR: Timed out waiting for the test assembly to finish.");
        sink.WriteSummary();
        return 2;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine("RUNNER ERROR: " + ex);
    sink.WriteSummary();
    return 2;
}
finally
{
    executor.Dispose();
    framework.Dispose();
}

sink.WriteSummary();
return sink.Failed > 0 ? 1 : 0;

sealed class SimpleFrameworkOptions : ITestFrameworkDiscoveryOptions, ITestFrameworkExecutionOptions
{
    private readonly Dictionary<string, object?> values = new();

    public T GetValue<T>(string name) => values.TryGetValue(name, out var value) ? (T)value! : default!;

    public void SetValue<T>(string name, T value) => values[name] = value;
}

sealed class NullDiagnosticSink : IMessageSink
{
    public bool OnMessage(IMessageSinkMessage message) => true;
}

sealed class RecordingMessageSink : IMessageSink
{
    private readonly object gate = new();
    private readonly string resultsPath;
    private readonly Dictionary<string, string> discovered = new();
    public int Passed { get; private set; }
    public int Failed { get; private set; }
    public int Skipped { get; private set; }
    public int Total { get; private set; }
    public ManualResetEventSlim Finished { get; } = new(false);

    public RecordingMessageSink(string resultsPath)
    {
        this.resultsPath = resultsPath;
        File.WriteAllText(resultsPath, string.Empty);
    }

    public bool OnMessage(IMessageSinkMessage message)
    {
        lock (gate)
        {
            switch (message)
            {
                case ITestCaseDiscoveryMessage discovery:
                    discovered[discovery.TestCase.UniqueID] = discovery.TestCase.DisplayName;
                    WriteLine($"DISCOVERED {discovery.TestCase.DisplayName}");
                    break;
                case ITestStarting starting:
                    Total++;
                    WriteLine($"START {NameOf(starting.Test)}");
                    break;
                case ITestPassed passed:
                    Passed++;
                    WriteLine($"PASS {NameOf(passed.Test)} ({passed.ExecutionTime:0.###}s)");
                    Record(passed.Test, "Passed", passed.ExecutionTime, Array.Empty<string>(),
                        Array.Empty<string>(), Array.Empty<string>(), passed.Output);
                    break;
                case ITestFailed failed:
                    Failed++;
                    WriteLine($"FAIL {NameOf(failed.Test)}");
                    for (var i = 0; i < failed.Messages.Length; i++)
                    {
                        var type = i < failed.ExceptionTypes.Length ? failed.ExceptionTypes[i] : "";
                        var stack = i < failed.StackTraces.Length ? failed.StackTraces[i] : "";
                        WriteLine($"  EXCEPTION[{i}] {type}");
                        WriteLine($"  MESSAGE[{i}] {failed.Messages[i]}");
                        if (!string.IsNullOrWhiteSpace(stack))
                            WriteLine($"  STACK[{i}]\n{stack}");
                    }
                    Record(failed.Test, "Failed", failed.ExecutionTime, failed.ExceptionTypes,
                        failed.Messages, failed.StackTraces, failed.Output);
                    break;
                case ITestSkipped skipped:
                    Skipped++;
                    WriteLine($"SKIP {NameOf(skipped.Test)}: {skipped.Reason}");
                    Record(skipped.Test, "Skipped", skipped.ExecutionTime, Array.Empty<string>(),
                        new[] { skipped.Reason ?? "" }, Array.Empty<string>(), skipped.Output);
                    break;
                case ITestAssemblyCleanupFailure cleanup:
                    WriteLine($"ASSEMBLY CLEANUP FAILURE: {string.Join(" | ", cleanup.Messages)}");
                    break;
                case ITestCollectionCleanupFailure cleanup:
                    WriteLine($"COLLECTION CLEANUP FAILURE: {string.Join(" | ", cleanup.Messages)}");
                    break;
                case ITestCaseCleanupFailure cleanup:
                    WriteLine($"TEST CASE CLEANUP FAILURE: {string.Join(" | ", cleanup.Messages)}");
                    break;
                case ITestAssemblyFinished:
                    Finished.Set();
                    break;
            }
        }
        return true;
    }

    private static string NameOf(ITest test) => test.TestCase.DisplayName;

    private static void WriteLine(string text)
    {
        Console.Out.WriteLine(text);
        Console.Out.Flush();
    }

    private void Record(ITest test, string outcome, decimal executionTime, string[] exceptionTypes,
        string[] messages, string[] stackTraces, string? output)
    {
        var testCase = test.TestCase;
        var method = testCase.TestMethod;
        var record = new
        {
            TestName = testCase.DisplayName,
            FullName = $"{method.TestClass.Class.Name}.{method.Method.Name}",
            Class = method.TestClass.Class.Name,
            Method = method.Method.Name,
            testCase.UniqueID,
            Outcome = outcome,
            ExecutionTime = executionTime,
            ExceptionTypes = exceptionTypes,
            Messages = messages,
            StackTraces = stackTraces,
            Output = output
        };
        File.AppendAllText(resultsPath, JsonSerializer.Serialize(record) + Environment.NewLine);
    }

    public void WriteSummary()
    {
        lock (gate)
        {
            var summary = new
            {
                Discovered = discovered.Count,
                Started = Total,
                Passed,
                Failed,
                Skipped,
                Completed = Passed + Failed + Skipped
            };
            var path = Path.Combine(Path.GetDirectoryName(resultsPath)!, "runner-summary.json");
            File.WriteAllText(path, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));
            WriteLine($"SUMMARY {JsonSerializer.Serialize(summary)}");
        }
    }
}
