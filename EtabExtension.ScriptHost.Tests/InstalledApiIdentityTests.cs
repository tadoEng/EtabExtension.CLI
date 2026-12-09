// Copyright (c) Thanh Tu. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using EtabExtension.ScriptHost.Api;
using EtabExtension.ScriptHost.Compile;
using EtabExtension.ScriptHost.Contract;
using EtabExtension.ScriptHost.Etabs;

namespace EtabExtension.ScriptHost.Tests;

public sealed class InstalledApiIdentityTests
{
    private const string ChildFlag = "SCRIPTHOST_TEST_API_IDENTITY_CHILD";

    // Mutation: removing the compile-time preload makes execution throw MissingFieldException on SapModel.
    [Fact]
    public async Task the_installed_api_keeps_one_identity_across_check_instrumentation_and_execution()
    {
        var dll = InstalledApiTests.InstalledDll;
        if (!File.Exists(dll)) Assert.Skip($"No installed ETABSv1.dll at {dll}");

        if (Environment.GetEnvironmentVariable(ChildFlag) == "1")
        {
            CheckInstrumentAndRun(dll);
            return;
        }

        // Other tests load the stub ETABSv1 into Default. Run just this test in its own process.
        using var harness = new Harness();
        var testDll = typeof(InstalledApiIdentityTests).Assembly.Location;
        var deps = JsonNode.Parse(File.ReadAllText(Path.ChangeExtension(testDll, ".deps.json")))!;
        // Exclude the stub from the child's trusted assemblies so LoadApi uses the installed path.
        foreach (var (_, target) in deps["targets"]!.AsObject())
        {
            foreach (var (_, library) in target!.AsObject())
                (library?["runtime"] as JsonObject)?.Remove("ETABSv1.dll");
        }
        // The host probes for dependencies beside the manifest.
        var childDeps = Path.ChangeExtension(testDll, $"{Guid.NewGuid():N}.deps.json");
        var report = Path.Combine(harness.Dir, "identity.xml");
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(childDeps);
        start.ArgumentList.Add(testDll);
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(InstalledApiIdentityTests).FullName}.{nameof(the_installed_api_keeps_one_identity_across_check_instrumentation_and_execution)}");
        start.ArgumentList.Add("-failSkips");
        start.ArgumentList.Add("-xml");
        start.ArgumentList.Add(report);
        start.Environment[ChildFlag] = "1";
        try
        {
            File.WriteAllText(childDeps, deps.ToJsonString());
            using var child = Process.Start(start)!;
            var cancellation = TestContext.Current.CancellationToken;
            var stdout = child.StandardOutput.ReadToEndAsync(cancellation);
            var stderr = child.StandardError.ReadToEndAsync(cancellation);
            await child.WaitForExitAsync(cancellation);
            Assert.True(child.ExitCode == 0, (await stdout) + (await stderr));
            var test = Assert.Single(XDocument.Load(report).Descendants("test"));
            Assert.Equal("Pass", (string?)test.Attribute("result"));
        }
        finally
        {
            File.Delete(childDeps);
        }
    }

    private static void CheckInstrumentAndRun(string dll)
    {
        static IEnumerable<Assembly> LoadedApis() => AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => assembly.GetName().Name == ScriptCompiler.EtabsAssemblyName);

        Assert.Empty(LoadedApis());
        using var harness = new Harness();
        var json = harness.Request("var entryUnits = SapModel.GetPresentUnits(); Log.Info(entryUnits.ToString());");
        json["etabsApiDll"] = dll;
        var (request, problems) = RequestValidator.Validate(RequestValidator.Parse(json.ToJsonString()), RequestVerb.Check);
        Assert.Empty(problems);
        Assert.NotNull(request);
        Assert.Empty(ScriptChecker.ValidateUnits(request.Raw.Units, dll));
        var members = MemberPolicy.Committed;
        var outcome = ScriptChecker.Check(request, members, out var compiled);
        Assert.True(outcome.Passed, string.Join(" | ", outcome.Diagnostics.Select(d => d.Message)));
        var instrumented = CallRewriter.Instrument(compiled!, members);
        Assert.False(instrumented.Refused, string.Join(" | ", instrumented.Refusals.Select(d => d.Message)));

        // This is where Attach would load the API. DispatchProxy supplies the model without COM.
        var api = ComSession.LoadApi(dll);
        var model = DispatchProxy.Create(api.GetType("ETABSv1.cSapModel", throwOnError: true)!, typeof(UnitModel));
        var log = new ScriptLog(request.Limits.OutputChars);
        var receipts = new Receipts(instrumented.Sites, TablePolicy.Committed, request.WriteFamilies, request.Limits.MaxReceipts, model: model);
        using (receipts.Install())
        {
            var state = instrumented.Script!.RunAsync(new HostGlobals(model, log, new ScriptChecks()), _ => true).GetAwaiter().GetResult();
            Assert.Null(state.Exception);
        }

        Assert.Same(api, Assert.Single(LoadedApis()));
        Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(api));
        Assert.Equal(Path.GetFullPath(dll), api.Location, ignoreCase: true);
        Assert.Equal(ReceiptOutcome.Returned, Assert.Single(receipts.Entries).Outcome);
        Assert.Equal(UnitModel.FakeUnit, log.Text.TrimEnd());
    }

    public class UnitModel : DispatchProxy
    {
        public const string FakeUnit = "kN_m_C";

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal("GetPresentUnits", targetMethod?.Name);
            return Enum.Parse(targetMethod!.ReturnType, FakeUnit);
        }
    }
}
