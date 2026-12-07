using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using TypeSharp.VM.Interpreter;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.HostApi;

/// <summary>
/// The error contract of guarded host functions. Invalid input data makes the function return null and nothing else, so the script can answer for itself. A failure of the environment
/// (an I/O or database error) is passed to <c>report</c> and thrown to the script as the runtime's recoverable error, <c>Error("Host function failed")</c>, which a <c>try/catch</c> can handle.
/// Every other exception (an argument of the wrong type, a call made in the wrong state) is a bug: it is not marked, so the script cannot catch it and the runtime rethrows it unchanged.
/// </summary>
internal static class HostFunctionGuard
{
    public static Func<TsValue[], TsValue?> Wrap(Func<TsValue[], TsValue?> function, Action<Exception> report)
    {
        return args =>
        {
            try
            {
                return function(args);
            }
            catch (BackendInputException)
            {
                return TsValue.Null;
            }
            catch (Exception ex) when (ex is IOException or DbException or DbUpdateException)
            {
                report(ex);
                throw new TsRecoverableHostException();
            }
        };
    }
}
