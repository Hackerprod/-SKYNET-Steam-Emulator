namespace SKYNET.Client.Services;

/// <summary>
/// The string tables of <see cref="Loc"/>: plain dictionaries in code, English is the neutral source and always complete, Spanish may lack keys
/// (they fall back to English). Keys are semantic ("Area.Item"), values keep {0}-style placeholders. Placeholder sets and plural pairs
/// (".one"/".other") must match between the two (--verify-i18n). Translated so far: Options window, Dialog buttons, tray menu, client reset report.
/// </summary>
internal static class LocStrings
{
    internal static readonly IReadOnlyDictionary<string, string> En = new Dictionary<string, string>
    {
        ["Loc.NativeName"] = "English",
        ["Common.Ok"] = "OK",
        ["Common.Cancel"] = "CANCEL",
        ["Common.Confirm"] = "CONFIRM",
        ["Common.Save"] = "SAVE",
        ["Options.WindowTitle"] = "Options",
        ["Options.Header"] = "OPTIONS",
        ["Options.ServerUrl"] = "SERVER URL",
        ["Options.Detect"] = "DETECT",
        ["Options.DiscoveryPort"] = "DISCOVERY PORT",
        ["Options.AutoDiscover"] = "Auto-discover on start",
        ["Options.Window"] = "WINDOW",
        ["Options.CloseToTray"] = "Close button minimizes to tray instead of exiting",
        ["Options.InterfaceLanguage"] = "INTERFACE LANGUAGE",
        ["Options.ClientData"] = "CLIENT DATA",
        ["Options.ClientDataHint"] = "Reset launcher temporary data. Game files and SKYNET Server data are never changed.",
        ["Options.ResetClient"] = "RESET CLIENT",
        ["Options.Searching"] = "Searching for server on the network...",
        ["Options.Found"] = "Found: {0}",
        ["Options.NoServer"] = "No server answered the broadcast. Enter the URL manually.",
        ["Options.InvalidUrl.Title"] = "Invalid URL",
        ["Options.InvalidUrl.Text"] = "Server URL cannot be empty.",
        ["Options.Reset.Title"] = "Reset client",
        ["Options.Reset.Text"] = "Remove SKYNET Steam Client temporary data? Game files and SKYNET Server data will not be changed.",
        ["Options.RemoveSettings.Title"] = "Remove settings?",
        ["Options.RemoveSettings.Text"] = "Also remove launcher configuration and launcher.log? Choose CANCEL to keep settings.",
        ["Options.RemoveSettings.Button"] = "REMOVE SETTINGS",
        ["Options.ResetDone.Title"] = "Reset complete",
        ["Reset.TempData"] = "Temporary client data",
        ["Reset.ConfigLogs"] = "Client configuration and logs",
        ["Reset.Removed"] = "{0}: removed.",
        ["Reset.NotFound"] = "{0}: not found.",
        ["Reset.Failed"] = "{0}: cleanup failed; skipped. {1}",
        ["Reset.Kept"] = "{0}: kept.",
        ["Tray.Open"] = "Open / Restore",
        ["Tray.Exit"] = "Exit",
    };

    internal static readonly IReadOnlyDictionary<string, string> Es = new Dictionary<string, string>
    {
        ["Loc.NativeName"] = "Espa\u00f1ol",
        ["Common.Ok"] = "Aceptar",
        ["Common.Cancel"] = "CANCELAR",
        ["Common.Confirm"] = "CONFIRMAR",
        ["Common.Save"] = "GUARDAR",
        ["Options.WindowTitle"] = "Opciones",
        ["Options.Header"] = "OPCIONES",
        ["Options.ServerUrl"] = "URL DEL SERVIDOR",
        ["Options.Detect"] = "DETECTAR",
        ["Options.DiscoveryPort"] = "PUERTO DE DETECCI\u00d3N",
        ["Options.AutoDiscover"] = "Detectar el servidor al iniciar",
        ["Options.Window"] = "VENTANA",
        ["Options.CloseToTray"] = "El bot\u00f3n de cerrar minimiza a la bandeja en lugar de salir",
        ["Options.InterfaceLanguage"] = "IDIOMA DE LA INTERFAZ",
        ["Options.ClientData"] = "DATOS DEL CLIENTE",
        ["Options.ClientDataHint"] = "Restablece los datos temporales del cliente. Los archivos de los juegos y los datos del servidor SKYNET nunca se modifican.",
        ["Options.ResetClient"] = "RESTABLECER CLIENTE",
        ["Options.Searching"] = "Buscando el servidor en la red...",
        ["Options.Found"] = "Encontrado: {0}",
        ["Options.NoServer"] = "Ning\u00fan servidor respondi\u00f3 a la b\u00fasqueda. Introduce la URL manualmente.",
        ["Options.InvalidUrl.Title"] = "URL no v\u00e1lida",
        ["Options.InvalidUrl.Text"] = "La URL del servidor no puede estar vac\u00eda.",
        ["Options.Reset.Title"] = "Restablecer cliente",
        ["Options.Reset.Text"] = "\u00bfEliminar los datos temporales de SKYNET Steam Client? Los archivos de los juegos y los datos del servidor SKYNET no se modificar\u00e1n.",
        ["Options.RemoveSettings.Title"] = "\u00bfEliminar los ajustes?",
        ["Options.RemoveSettings.Text"] = "\u00bfEliminar tambi\u00e9n la configuraci\u00f3n del cliente y launcher.log? Elige CANCELAR para conservar los ajustes.",
        ["Options.RemoveSettings.Button"] = "ELIMINAR AJUSTES",
        ["Options.ResetDone.Title"] = "Restablecimiento completo",
        ["Reset.TempData"] = "Datos temporales del cliente",
        ["Reset.ConfigLogs"] = "Configuraci\u00f3n y registros del cliente",
        ["Reset.Removed"] = "{0}: eliminados.",
        ["Reset.NotFound"] = "{0}: no encontrados.",
        ["Reset.Failed"] = "{0}: no se pudo limpiar; omitidos. {1}",
        ["Reset.Kept"] = "{0}: conservados.",
        ["Tray.Open"] = "Abrir / Restaurar",
        ["Tray.Exit"] = "Salir",
    };
}
