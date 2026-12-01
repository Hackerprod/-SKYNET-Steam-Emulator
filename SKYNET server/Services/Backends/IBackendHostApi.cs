using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>A group of host functions registered into every module runtime under the <c>be</c> namespace.</summary>
internal interface IBackendHostApi
{
    IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions();
}
