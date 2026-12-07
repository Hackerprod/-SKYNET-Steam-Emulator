using System.Diagnostics;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services;

public static partial class GcScriptSelfCheck
{
    private const uint ContractsCheckAppId = 570;

    // A contracts DLL listed after "server" in gc.json wins over the server's types of the same name, replacing the file changes
    // the next encode/decode without a restart, and an app without the DLL keeps the server's contracts.
    private static bool ExpectContractsDll(string contentRoot, Action<string> write)
    {
        var project = Path.Combine(contentRoot, "GC", "tools", "DotaContracts", "DotaContracts.csproj");
        if (!File.Exists(project))
        {
            write($"contracts dll: project not found: {project}");
            return false;
        }

        var scratch = Path.Combine(Path.GetTempPath(), "skynet-gc-contracts-check", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(scratch);
            var unique = Guid.NewGuid().ToString("N")[..8];
            var dllV1 = BuildTestContractsDll(project, scratch, "v1", $"SkynetCheckContracts_{unique}_1", "skynet_marker", 98, write);
            var dllV2 = BuildTestContractsDll(project, scratch, "v2", $"SkynetCheckContracts_{unique}_2", "skynet_marker_two", 97, write);
            if (dllV1 == null || dllV2 == null)
            {
                return false;
            }

            var baselineRoot = Path.Combine(scratch, "baseline", "570");
            var dllRoot = Path.Combine(scratch, "withdll", "570");
            WriteContractsApp(baselineRoot, null);
            WriteContractsApp(dllRoot, "contracts/test.dll");
            var serverAssembly = typeof(GameCoordinatorScriptPlugin).Assembly;
            var codec = new GameCoordinatorProtoCodec();

            // Each call loads the app definition again, as the plugin does for every message.
            void Configure(string appRoot)
            {
                codec.ConfigureApp(GameCoordinatorAppCatalog.LoadApp(ContractsCheckAppId, appRoot), serverAssembly);
            }

            string? Try(Action action)
            {
                try
                {
                    action();
                    return null;
                }
                catch (Exception ex)
                {
                    return ex.Message;
                }
            }

            byte[] Encode(string field, string value)
            {
                var obj = new TsObject("CMsgClientPingData");
                obj.SetField(field, TsValue.FromString(value));
                return codec.Encode(ContractsCheckAppId, "CMsgClientPingData", new TsObjectValue(obj));
            }

            string? DecodedField(byte[] payload, string field)
            {
                var decoded = codec.Decode(ContractsCheckAppId, "CMsgClientPingData", payload) as TsObjectValue;
                return decoded?.Value.GetField(field) is TsStringValue text ? text.Value : null;
            }

            var ok = true;

            // The baseline app has only the server contracts: the test field does not exist.
            Configure(baselineRoot);
            var baselineError = Try(() => Encode("skynetMarker", "a"));
            var baselineOk = baselineError != null && baselineError.Contains("Unknown field", StringComparison.Ordinal);
            write($"contracts dll: baseline app rejects the test field -> {baselineError ?? "accepted"}, ok={baselineOk}");
            ok &= baselineOk;

            // Server then DLL: the type name exists in both, the DLL's type is used and no ambiguity is reported.
            File.Copy(dllV1, Path.Combine(dllRoot, "contracts", "test.dll"), overwrite: true);
            Configure(dllRoot);
            string? roundTrip = null;
            var v1Error = Try(() => roundTrip = DecodedField(Encode("skynetMarker", "a"), "skynetMarker"));
            var v1Ok = v1Error == null && roundTrip == "a";
            write($"contracts dll: later source wins -> roundTrip={roundTrip ?? v1Error}, ok={v1Ok}");
            ok &= v1Ok;

            // Replacing the file (new assembly name, new size) takes effect on the next call, without restart.
            File.Copy(dllV2, Path.Combine(dllRoot, "contracts", "test.dll"), overwrite: true);
            File.SetLastWriteTimeUtc(Path.Combine(dllRoot, "contracts", "test.dll"), DateTime.UtcNow.AddMinutes(1));
            Configure(dllRoot);
            string? roundTripTwo = null;
            var v2Error = Try(() => roundTripTwo = DecodedField(Encode("skynetMarkerTwo", "b"), "skynetMarkerTwo"));
            var oldFieldError = Try(() => Encode("skynetMarker", "a"));
            var v2Ok = v2Error == null && roundTripTwo == "b" && oldFieldError != null;
            write($"contracts dll: replaced file -> new field roundTrip={roundTripTwo ?? v2Error}, old field rejected={oldFieldError != null}, ok={v2Ok}");
            ok &= v2Ok;

            // The baseline app is still the server's contracts after the DLL app loaded.
            Configure(baselineRoot);
            var stillError = Try(() => Encode("skynetMarkerTwo", "b"));
            var stillOk = stillError != null && stillError.Contains("Unknown field", StringComparison.Ordinal);
            write($"contracts dll: baseline app unaffected -> {stillError ?? "accepted"}, ok={stillOk}");
            ok &= stillOk;

            // Two different types for one name inside ONE source stay an error (the server has such a pair), also with the DLL listed.
            var ambiguousName = "CMsgSteamDatagramCertificate";
            Configure(dllRoot);
            var ambiguousError = Try(() => codec.Decode(ContractsCheckAppId, ambiguousName, Array.Empty<byte>()));
            var ambiguousOk = ambiguousError != null && ambiguousError.Contains("ambiguous", StringComparison.Ordinal);
            write($"contracts dll: ambiguity inside one source still errors -> {ambiguousError ?? "resolved"}, ok={ambiguousOk}");
            ok &= ambiguousOk;
            return ok;
        }
        catch (Exception ex)
        {
            write($"contracts dll: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            try
            {
                Directory.Delete(scratch, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void WriteContractsApp(string appRoot, string? dll)
    {
        Directory.CreateDirectory(Path.Combine(appRoot, "contracts"));
        File.WriteAllText(Path.Combine(appRoot, "main.ts"), "export function handle(): boolean { return false; }\n");
        var sources = dll == null
            ? "{ \"assembly\": \"server\" }"
            : $"{{ \"assembly\": \"server\" }}, {{ \"assembly\": \"{dll}\" }}";
        File.WriteAllText(
            Path.Combine(appRoot, "gc.json"),
            $"{{ \"appId\": {ContractsCheckAppId}, \"entryPoint\": \"main.ts\", \"protoContracts\": {{ \"sources\": [ {sources} ] }} }}\n");
    }

    // Builds a DLL holding one contract, CMsgClientPingData with one extra string field, with the same project the real DLL uses.
    private static string? BuildTestContractsDll(
        string project, string scratch, string label, string assemblyName, string extraField, int extraTag, Action<string> write)
    {
        var buildRoot = Path.Combine(scratch, "build-" + label);
        var sourceDir = Path.Combine(buildRoot, "src");
        var outDir = Path.Combine(buildRoot, "out");
        Directory.CreateDirectory(sourceDir);
        var projectCopy = Path.Combine(buildRoot, "DotaContracts.csproj");
        File.Copy(project, projectCopy);
        File.WriteAllText(
            Path.Combine(sourceDir, "PingData.cs"),
            $$"""
            [global::ProtoBuf.ProtoContract(Name = @"CMsgClientPingData")]
            public sealed class CMsgClientPingData
            {
                [global::ProtoBuf.ProtoMember(10, Name = @"region_ping_failed_bitmask")]
                public ulong RegionPingFailedBitmask { get; set; }

                [global::ProtoBuf.ProtoMember({{extraTag}}, Name = @"{{extraField}}")]
                public string? Marker { get; set; }
            }
            """);

        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[]
                 {
                     "build", projectCopy, "-c", "Release", "-o", outDir, "-nologo", "-v:q", "/nodeReuse:false",
                     $"-p:ContractsSourceDir={sourceDir}{Path.DirectorySeparatorChar}", "-p:ContractsServerSources=false",
                     $"-p:ContractsAssemblyName={assemblyName}"
                 })
        {
            start.ArgumentList.Add(argument);
        }

        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(180_000))
        {
            process.Kill(entireProcessTree: true);
            write($"contracts dll: test build {label} timed out");
            return null;
        }

        var dll = Path.Combine(outDir, assemblyName + ".dll");
        if (process.ExitCode != 0 || !File.Exists(dll))
        {
            write($"contracts dll: test build {label} failed (exit {process.ExitCode}): {output.Result} {error.Result}");
            return null;
        }

        write($"contracts dll: test build {label} -> {assemblyName} in {watch.Elapsed.TotalSeconds:0.0} s");
        return dll;
    }
}
