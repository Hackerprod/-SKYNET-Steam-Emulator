namespace SKYNET_server.Services.Backends;

/// <summary>
/// Data that came from outside the module (request text, a token, base64 or hex text, key material) is not valid for the conversion asked of a host function.
/// It is not a fault of the host or the module: the function returns null without failing the request, so the handler can answer 400 itself.
/// </summary>
internal sealed class BackendInputException(string message, Exception? inner = null) : Exception(message, inner);
