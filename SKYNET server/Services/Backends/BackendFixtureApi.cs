using SKYNET_server.Services.HostApi;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>Host functions to read files of the module's <c>fixtures</c> folder. Paths are relative with <c>/</c> separators; no <c>..</c>, no root.</summary>
internal sealed class BackendFixtureApi : IBackendHostApi
{
    private readonly string _folder;

    public BackendFixtureApi(string fixturesFolder)
    {
        _folder = fixturesFolder;
    }

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beFixtureExists", a => TsValue.FromBool(File.Exists(Resolve(BackendArgs.String(a, 0, "beFixtureExists.path")))));
        yield return ("beFixtureBytes", a => BackendArgs.Bytes(File.ReadAllBytes(Resolve(BackendArgs.String(a, 0, "beFixtureBytes.path")))));
    }

    private string Resolve(string path)
    {
        if (path.Length == 0 || path.Contains('\\') || path.Contains(':') || path.StartsWith('/') || path.Split('/').Any(part => part is "" or "." or ".."))
        {
            throw new InvalidOperationException("fixture path '" + path + "' must be relative, use '/' and contain no '..'");
        }

        return Path.Combine(_folder, path.Replace('/', Path.DirectorySeparatorChar));
    }
}
