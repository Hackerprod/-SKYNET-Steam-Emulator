using System.Globalization;
using System.Text;

namespace SKYNET.OrigSpike;

/// <summary>SDR network config JSON: copied from steam_api\Steamworks\Implementation\SteamHTTP.cs (the part that builds the config from the server's relay list).</summary>
internal static class SdrConfig
{
        // Full SDR network config modelled on the reference coordinator's
        // GetSDRConfig endpoint, edited with our own relay address. The certs
        // are CertTool-style CA certs regenerated for the emulator CA patched
        // into steamnetworkingsockets.dll, not the old 2021 AE8D root.
        private static readonly string[] SdrConfigCerts =
        {
            "Ii4IARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsKfX9QGzqjxvNMkA+v31mfE0jEauJQR50GDcixRlwb+hcaZzjP4Rf8o4cZJdyASZ0sTm/cxo84lz6OIvu71W69ufkS/+s62qgGGoD",
            "IjwIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUJrVEFCO0iNQ+pQ+UH4p9f1AbOqPG80yQDeIEI62KYx3jxivmSsn8+ZCR6G5Cx4OykN2+j7vqmDXyI/ixPXzWQ2IN/0Vei9LwKQrR4D1ZqKNXFmJv9OIRQ0=",
            "IjIIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsULLKNCn1/UBs6o8bzTJAGHXwo6qT26fP4hQ9ZBC6EY+GsZpMHXSqXCKJeKw1bPkAzSp8lozfP8HXOGDFxsWRCBkmEt6iK29GVnJfM3GZAQ==",
            "IjIIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUNiiQSn1/UBs6o8bzTJA4GeaOYoTnj1dPxfowErcoUqiQ9Y1dreTq80k61isymuqh6jXlSrSb9UxWOYiHeU4EFS0RMyK46yakMe9YvERAg==",
            "IjYIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUKSZFVDcoUIp9f1AbOqPG80yQAWnjxLJBPsIscy+QBX2IAxn3nW8qesT5/6yWIcxeQ5UAMSreqBk9OxkaWb0JDbV9hED21gMFwwSwAVXS7w57wg=",
            "IjYIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUJrWE1CK+BQp9f1AbOqPG80yQPe6oyKSTCwaqh7CFm3NPpmy+F0v0PwUtIBSw72LfcJXE6gsHdJStyKNSWHzwaQU3fQvSCW4mAsSHRNN9ACZZws=",
            "IjYIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUKSZFVDcoUIp9f1AbOqPG80yQAWnjxLJBPsIscy+QBX2IAxn3nW8qesT5/6yWIcxeQ5UAMSreqBk9OxkaWb0JDbV9hED21gMFwwSwAVXS7w57wg=",
            "IjcIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsULgDUIgEUKoGKfX9QGzqjxvNMkDdtqMy/lVDuntmqf87orV0++4pcO4EJw5srMil3F1J98UfakM4fJWlQSPcsROyEKPGZzKzGb+Xu1jvIBUP3wEF",
            "IjoIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUKLCPlCS8z9Qmr5DKfX9QGzqjxvNMkBUzZfJdXLs22BjNUUv/GgJCmLluyG/L7qavF2S6YxAKVLJ0MNRBSVIIA7ffyH/PWHwuuMtlmImrQ/Jy1T9BIUM",
            "IjsIARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUMYFUNAFUNoFUJixECn1/UBs6o8bzTJAYSjeD9rxx1Ebye6SUwvQEMLrkSkNQnwlCd7/zLdgiRnOpbCEsSr8XmCwE+7MbNqq4VVBSREvGwxkX7Ec/reMAQ==",
            "Ij4IARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsULoEULAGUICKD1DexwxQZin1/UBs6o8bzTJAqPgvi4s+yjuARGZbWm33QDZzeBIc0H8PxCIRGgbhzlAMgwaTm9K2Sfs454w8joKgKLOyoc6Zw8kWhsngUZW7Bg==",
            "Ij4IARIg/qqXwyx+W/aE34bxIPPEDHhdzs3ty5H8Ij5U52qjD1lFPmRVak2+lzZsUOyjHFDtoxxQ7qMcULLkHin1/UBs6o8bzTJAfHCetKqWilvc89+cwmkVh5wHJ9RqWyfqzo7fnYOObrz+5iPAN97T0Lohsu4GfzPTPftpcJ+OlmMgxUOjcW/YCg=="
        };

        private sealed class SdrRelayEntry
        {
            public string PopId;
            public string Address;
            public int Port;
            public string Description;
            public double Longitude;
            public double Latitude;
            public int Partners;
            public int Tier;
        }

        private sealed class SdrTypicalPingEntry
        {
            public string From;
            public string To;
            public int Ping;
        }

        private static string BuildSdrConfigJson()
        {
            string iniPath = Path.Combine(
            AppContext.BaseDirectory,
            "SKYNET",
            "sdr-relays.ini"
            );

            // The server owns and serves the SDR POP list; a local file next to the
            // executable is only a fallback for offline / server-less runs.
            string iniText = GetServerSdrIni();
            string iniSource = "server";

            if (iniText == null)
            {
                if (!File.Exists(iniPath))
                {
                    throw new FileNotFoundException(
                        "SDR relay config not found (server did not provide it and no local file exists)",
                        iniPath
                    );
                }

                iniText = File.ReadAllText(iniPath);
                iniSource = "local file";
            }

            if (!string.Equals(LastSdrIniSource, iniSource, StringComparison.Ordinal))
            {
                LastSdrIniSource = iniSource;
                SteamEmulator.Write("SteamHTTP", $"SDR relay config source: {iniSource}");
            }

            var values = ParseIni(iniText);

            uint revision = 1786739253;

            if (
                values.TryGetValue("SDR", out var sdr) &&
                sdr.TryGetValue("Revision", out var revisionText) &&
                uint.TryParse(revisionText, out var parsedRevision)
            )
            {
                revision = parsedRevision;
            }

            var relays = new List<SdrRelayEntry>();
            var typicalPings = new List<SdrTypicalPingEntry>();

            foreach (var section in values)
            {
                if (section.Key.StartsWith(
                    "Relay.",
                    StringComparison.OrdinalIgnoreCase))
                {
                    string popId =
                        section.Key.Substring("Relay.".Length);

                    var v = section.Value;

                    relays.Add(new SdrRelayEntry
                    {
                        PopId = popId,

                        Address =
                            GetIni(v, "Address", "127.0.0.1"),

                        Port =
                            GetIniInt(v, "Port", 28009),

                        Description =
                            GetIni(v, "Description", popId),

                        Longitude =
                            GetIniDouble(v, "Longitude", 0),

                        Latitude =
                            GetIniDouble(v, "Latitude", 0),

                        Partners =
                            GetIniInt(v, "Partners", 1),

                        Tier =
                            GetIniInt(v, "Tier", 0)
                    });

                    continue;
                }

                if (section.Key.StartsWith(
                    "TypicalPing.",
                    StringComparison.OrdinalIgnoreCase))
                {
                    var v = section.Value;

                    typicalPings.Add(new SdrTypicalPingEntry
                    {
                        From = GetIni(v, "From", ""),
                        To = GetIni(v, "To", ""),
                        Ping = GetIniInt(v, "Ping", 1)
                    });
                }
            }

            if (relays.Count == 0)
            {
                throw new InvalidOperationException(
                    "sdr-relays.ini contains no [Relay.*] sections"
                );
            }

            var sb = new StringBuilder();

            sb.Append("{\"revision\":");
            sb.Append(revision);
            sb.Append(",\"pops\":{");

            for (int i = 0; i < relays.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                var relay = relays[i];

                sb.Append('"');
                sb.Append(JsonEscape(relay.PopId));
                sb.Append("\":{");

                sb.Append("\"desc\":\"");
                sb.Append(JsonEscape(relay.Description));
                sb.Append("\",");

                sb.Append("\"geo\":[");
                sb.Append(
                    relay.Longitude.ToString(
                        CultureInfo.InvariantCulture));
                sb.Append(',');
                sb.Append(
                    relay.Latitude.ToString(
                        CultureInfo.InvariantCulture));
                sb.Append("],");

                sb.Append("\"partners\":");
                sb.Append(relay.Partners);
                sb.Append(',');

                sb.Append("\"tier\":");
                sb.Append(relay.Tier);
                sb.Append(',');

                sb.Append("\"relays\":[{");

                sb.Append("\"ipv4\":\"");
                sb.Append(JsonEscape(relay.Address));
                sb.Append("\",");

                sb.Append("\"port_range\":[");
                sb.Append(relay.Port);
                sb.Append(',');
                sb.Append(relay.Port);
                sb.Append("]}]}");
            }

            sb.Append("},");

            sb.Append("\"certs\":[");
            for (int i = 0; i < SdrConfigCerts.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append('"');
                sb.Append(JsonEscape(SdrConfigCerts[i]));
                sb.Append('"');
            }
            sb.Append("],");

            sb.Append(
                "\"p2p_share_ip\":{\"cn\":20,\"default\":40,\"ru\":20},"
            );

            sb.Append(
                "\"relay_public_key\":\"5AC884C1045BA0FF44142AC8DCA51B8A98C8F1CB4FEE36284AFBE92FCF594932\","
            );

            sb.Append("\"revoked_keys\":[],");

            sb.Append("\"typical_pings\":[");

            bool firstPing = true;

            foreach (var ping in typicalPings)
            {
                if (
                    string.IsNullOrEmpty(ping.From) ||
                    string.IsNullOrEmpty(ping.To))
                {
                    continue;
                }

                if (!firstPing)
                {
                    sb.Append(',');
                }

                firstPing = false;

                sb.Append("[\"");
                sb.Append(JsonEscape(ping.From));
                sb.Append("\",\"");
                sb.Append(JsonEscape(ping.To));
                sb.Append("\",");
                sb.Append(ping.Ping);
                sb.Append(']');
            }

            sb.Append("],");
            sb.Append("\"success\":true}");

            return sb.ToString();
        }

        private static string LastSdrIniSource;
        private static string CachedServerSdrIni;
        private static DateTime CachedServerSdrIniUtc = DateTime.MinValue;
        private static readonly object SdrIniLock = new object();

        // Fetches the generated sdr-relays.ini from the server. A successful answer is
        // reused for a minute and a failure is not retried for a few seconds, so the
        // SteamNetworkingSockets config-fetch retry loop cannot stall the game thread.
        private static string GetServerSdrIni()
        {
            lock (SdrIniLock)
            {
                var age = DateTime.UtcNow - CachedServerSdrIniUtc;
                if (CachedServerSdrIni != null && age < TimeSpan.FromSeconds(60))
                {
                    return CachedServerSdrIni;
                }

                if (CachedServerSdrIni == null && age < TimeSpan.FromSeconds(5))
                {
                    return null;
                }

                string fetched = null;
                try
                {
                    fetched = Srv.GetSdrRelayIni();
                }
                catch (Exception ex)
                {
                    SteamEmulator.Write("SteamHTTP", $"SDR relay config fetch from server failed: {ex.Message}");
                }

                CachedServerSdrIni = fetched ?? CachedServerSdrIni;
                CachedServerSdrIniUtc = DateTime.UtcNow;
                return fetched ?? CachedServerSdrIni;
            }
        }

        private static Dictionary<
            string,
            Dictionary<string, string>
        > ParseIni(string text)
        {
            var result =
                new Dictionary<
                    string,
                    Dictionary<string, string>
                >(StringComparer.OrdinalIgnoreCase);

            Dictionary<string, string> current = null;

            foreach (string rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();

                if (
                    line.Length == 0 ||
                    line.StartsWith(";") ||
                    line.StartsWith("#"))
                {
                    continue;
                }

                if (
                    line.StartsWith("[") &&
                    line.EndsWith("]"))
                {
                    string section =
                        line.Substring(
                            1,
                            line.Length - 2
                        ).Trim();

                    current =
                        new Dictionary<string, string>(
                            StringComparer.OrdinalIgnoreCase
                        );

                    result[section] = current;
                    continue;
                }

                if (current == null)
                {
                    continue;
                }

                int equals = line.IndexOf('=');

                if (equals <= 0)
                {
                    continue;
                }

                string key =
                    line.Substring(0, equals).Trim();

                string value =
                    line.Substring(equals + 1).Trim();

                current[key] = value;
            }

            return result;
        }

        private static string GetIni(
            Dictionary<string, string> values,
            string key,
            string fallback)
        {
            return values.TryGetValue(key, out var value)
                ? value
                : fallback;
        }

        private static int GetIniInt(
            Dictionary<string, string> values,
            string key,
            int fallback)
        {
            return
                values.TryGetValue(key, out var text) &&
                int.TryParse(text, out var value)
                    ? value
                    : fallback;
        }

        private static double GetIniDouble(
            Dictionary<string, string> values,
            string key,
            double fallback)
        {
            if (!values.TryGetValue(key, out var text))
            {
                return fallback;
            }

            return double.TryParse(
                text,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var value)
                    ? value
                    : fallback;
        }

        private static string JsonEscape(string value)
        {
            if (value == null)
            {
                return "";
            }

            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"");
        }


    public static string Json => BuildSdrConfigJson();
}
