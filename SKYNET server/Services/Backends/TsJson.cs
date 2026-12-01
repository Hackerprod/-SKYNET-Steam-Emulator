using System.Text.Json;
using TypeSharp.VM.Memory;

namespace SKYNET_server.Services.Backends;

/// <summary>Converts between JSON and VM values. Integers become Int32 (else Int64), fractions Float64, JSON null becomes null.</summary>
public static class TsJson
{
    public static TsValue FromText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return FromElement(doc.RootElement);
    }

    public static TsValue FromElement(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var obj = new TsObject("Object");
                foreach (var property in e.EnumerateObject())
                {
                    obj.SetField(property.Name, FromElement(property.Value));
                }

                return new TsObjectValue(obj);
            }
            case JsonValueKind.Array:
            {
                var array = new TsArray();
                foreach (var item in e.EnumerateArray())
                {
                    array.Add(FromElement(item));
                }

                return new TsArrayValue(array);
            }
            case JsonValueKind.String:
                return TsValue.FromString(e.GetString() ?? string.Empty);
            case JsonValueKind.Number:
                if (e.TryGetInt32(out var i32))
                {
                    return TsValue.FromInt32(i32);
                }

                return e.TryGetInt64(out var i64) ? TsValue.FromInt64(i64) : TsValue.FromFloat64(e.GetDouble());
            case JsonValueKind.True:
                return TsValue.FromBool(true);
            case JsonValueKind.False:
                return TsValue.FromBool(false);
            default:
                return TsValue.Null;
        }
    }

    public static string ToText(TsValue value)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            Write(writer, value, 0);
        }

        return System.Text.Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static void Write(Utf8JsonWriter w, TsValue value, int depth)
    {
        if (depth > 64)
        {
            throw new InvalidOperationException("value is nested deeper than 64 levels");
        }

        switch (value)
        {
            case TsNull or TsVoid:
                w.WriteNullValue();
                break;
            case TsBoolValue b:
                w.WriteBooleanValue(b.Value);
                break;
            case TsInt32Value i:
                w.WriteNumberValue(i.Value);
                break;
            case TsInt64Value l:
                w.WriteNumberValue(l.Value);
                break;
            case TsUInt64Value u:
                w.WriteNumberValue(u.Value);
                break;
            case TsFloat32Value f:
                WriteDouble(w, f.Value);
                break;
            case TsFloat64Value d:
                WriteDouble(w, d.Value);
                break;
            case TsStringValue s:
                w.WriteStringValue(s.Value);
                break;
            case TsBigIntValue big:
                w.WriteStringValue(big.Value.ToString());
                break;
            case TsUint8ArrayValue bytes:
                w.WriteStartArray();
                foreach (var b in bytes.Value)
                {
                    w.WriteNumberValue(b);
                }

                w.WriteEndArray();
                break;
            case TsArrayValue a:
                w.WriteStartArray();
                for (var k = 0; k < a.Value.Count; k++)
                {
                    Write(w, a.Value.Get(k), depth + 1);
                }

                w.WriteEndArray();
                break;
            case TsObjectValue o:
                w.WriteStartObject();
                foreach (var (name, field) in o.Value.Fields)
                {
                    w.WritePropertyName(name);
                    Write(w, field, depth + 1);
                }

                w.WriteEndObject();
                break;
            default:
                throw new InvalidOperationException("a " + value.ValueType + " value cannot be stored as JSON");
        }
    }

    private static void WriteDouble(Utf8JsonWriter w, double d)
    {
        if (double.IsFinite(d))
        {
            w.WriteNumberValue(d);
        }
        else
        {
            w.WriteNullValue();
        }
    }
}
