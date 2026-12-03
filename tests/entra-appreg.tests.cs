#!/usr/bin/env -S dotnet --
#:property TargetFramework=net11.0
#:property AssemblyName=EntraAppReg.Tests
#:property ImplicitUsings=enable
#:property Nullable=enable
#:property PublishAot=false
#:property PackAsTool=false
#:ref ../src/EntraAppReg.Core.cs
#:include TestKit.cs
#:include CliTests.cs
#:include GraphTests.cs
#:include FileAndVaultTests.cs
#:include WorkflowTests.cs
#:include EntryAndAuthTests.cs

// Test runner for entra-appreg. HTTP tests run against a local mock server (Graph) or an
// in-process fake transport (Key Vault SDK), so they exercise the real client settings.
//
// Run all tests:        dotnet tests/entra-appreg.tests.cs
// Run matching tests:   dotnet tests/entra-appreg.tests.cs -- Graph
//
// Every public static method on the suites below is a test. Exit code 0 means all passed.

using System.Diagnostics;
using System.Reflection;

Type[] suites =
[
    typeof(CliTests), typeof(GraphTests), typeof(ExportTests),
    typeof(ReportTests), typeof(KeyVaultTests), typeof(WorkflowTests),
    typeof(EntryTests), typeof(AuthTests),
];
string? filter = args.FirstOrDefault();
int passed = 0;
List<string> failures = [];
var total = Stopwatch.StartNew();

foreach (Type suite in suites)
{
    foreach (MethodInfo test in suite.GetMethods(BindingFlags.Public | BindingFlags.Static).OrderBy(m => m.MetadataToken))
    {
        string name = $"{suite.Name}.{test.Name}";
        if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            continue;
        }
        try
        {
            if (test.Invoke(null, null) is Task task)
            {
                await task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            passed++;
            Console.WriteLine($"  PASS  {name}");
        }
        catch (Exception ex)
        {
            Exception cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            failures.Add(name);
            Console.WriteLine($"  FAIL  {name}\n        {cause.GetType().Name}: {cause.Message.Replace("\n", "\n        ")}");
        }
    }
}

Console.WriteLine($"\n{passed} passed, {failures.Count} failed ({total.Elapsed.TotalSeconds:0.0}s)");
return failures.Count == 0 ? 0 : 1;
