using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.HostApi;

/// <summary>A group of host functions registered into every module runtime under the <c>be</c> namespace.</summary>
internal interface IBackendHostApi
{
    IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions();
}
