using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>Reads host-function arguments. Absent values arrive as <see cref="TsVoid"/> or <see cref="TsNull"/>; wrong types throw (a host fault: the handler ends in the 500 path), see <see cref="Input{T}"/> for invalid data.</summary>
internal static class BackendArgs
{
    public static bool Absent(TsValue[] args, int index) => index >= args.Length || args[index] is TsNull or TsVoid;

    public static string String(TsValue[] args, int index, string name)
    {
        return index < args.Length && args[index] is TsStringValue s ? s.Value : throw new InvalidOperationException(name + ": expected a string");
    }

    public static byte[] Bytes(TsValue[] args, int index, string name)
    {
        return index < args.Length && args[index] is TsUint8ArrayValue b ? b.Value : throw new InvalidOperationException(name + ": expected a Uint8Array");
    }

    public static int Int(TsValue[] args, int index, string name)
    {
        if (index < args.Length)
        {
            switch (args[index])
            {
                case TsInt32Value i:
                    return i.Value;
                case TsInt64Value l when l.Value is >= int.MinValue and <= int.MaxValue:
                    return (int)l.Value;
                case TsFloat64Value d when d.Value is >= int.MinValue and <= int.MaxValue:
                    return (int)d.Value;
            }
        }

        throw new InvalidOperationException(name + ": expected an integer");
    }

    public static bool Bool(TsValue[] args, int index, string name)
    {
        return index < args.Length && args[index] is TsBoolValue b ? b.Value : throw new InvalidOperationException(name + ": expected a boolean");
    }

    public static TsValue Bytes(byte[] value) => new TsUint8ArrayValue(value);

    /// <summary>Runs a conversion of data that came from outside the module; the exceptions such data causes become <see cref="BackendInputException"/>.</summary>
    public static T Input<T>(Func<T> convert)
    {
        try
        {
            return convert();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or DecoderFallbackException or CryptographicException or ArgumentException or InvalidDataException)
        {
            throw new BackendInputException(ex.Message, ex);
        }
    }
}
