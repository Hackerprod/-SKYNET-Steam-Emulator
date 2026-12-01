using System.Text;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>Host functions for data conversion: JSON parse, UTF-8, base64 (standard and url-safe) and hex. Text or bytes that are not valid for the conversion give null (see <see cref="BackendInputException"/>).</summary>
internal sealed class BackendDataApi : IBackendHostApi
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public IEnumerable<(string Name, Func<TsValue[], TsValue?> Function)> Functions()
    {
        yield return ("beJsonParse", a => Decode(a, "beJsonParse.text", TsJson.FromText));
        yield return ("beUtf8Encode", a => BackendArgs.Bytes(Encoding.UTF8.GetBytes(BackendArgs.String(a, 0, "beUtf8Encode.text"))));
        yield return ("beUtf8Decode", a =>
        {
            var bytes = BackendArgs.Bytes(a, 0, "beUtf8Decode.bytes");
            return BackendArgs.Input(() => TsValue.FromString(StrictUtf8.GetString(bytes)));
        });
        yield return ("beBase64Encode", a => TsValue.FromString(Base64Encode(BackendArgs.Bytes(a, 0, "beBase64Encode.bytes"), BackendArgs.Bool(a, 1, "beBase64Encode.urlSafe"))));
        yield return ("beBase64Decode", a => Decode(a, "beBase64Decode.text", text => BackendArgs.Bytes(Base64Decode(text))));
        yield return ("beHexEncode", a => TsValue.FromString(Convert.ToHexString(BackendArgs.Bytes(a, 0, "beHexEncode.bytes")).ToLowerInvariant()));
        yield return ("beHexDecode", a => Decode(a, "beHexDecode.text", text => BackendArgs.Bytes(Convert.FromHexString(text))));
    }

    private static TsValue Decode(TsValue[] args, string name, Func<string, TsValue> convert)
    {
        var text = BackendArgs.String(args, 0, name);
        return BackendArgs.Input(() => convert(text));
    }

    /// <summary>Standard alphabet with padding, or the url-safe alphabet without padding.</summary>
    public static string Base64Encode(byte[] data, bool urlSafe)
    {
        var text = Convert.ToBase64String(data);
        return urlSafe ? text.TrimEnd('=').Replace('+', '-').Replace('/', '_') : text;
    }

    /// <summary>Accepts both alphabets, with or without padding.</summary>
    public static byte[] Base64Decode(string text)
    {
        var standard = text.Trim().Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(standard.PadRight(standard.Length + (4 - standard.Length % 4) % 4, '='));
    }
}
