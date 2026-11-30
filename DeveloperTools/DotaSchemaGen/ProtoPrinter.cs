using System.Text;
using Google.Protobuf.Reflection;

namespace SKYNET.DotaSchemaGen;

/// <summary>
/// Prints a FileDescriptorProto back as .proto source, in memory only. protobuf-net.Reflection cannot resolve
/// cross file types of packageless files from binary descriptors, but its .proto parser can, so the text is
/// the hand-over format between the extracted descriptors and the C# generator.
/// Dropped on purpose: services, extension definitions / custom options, imports of google/* and
/// valveextensions.proto (nothing the C# contracts need).
/// </summary>
internal static class ProtoPrinter
{
    public static bool IsSkippedFile(string name) =>
        name.StartsWith("google/", StringComparison.Ordinal) || name == "valveextensions.proto";

    public static string Print(FileDescriptorProto fd, IReadOnlyDictionary<string, (FieldDescriptorProto Key, FieldDescriptorProto Value)> maps)
    {
        var sb = new StringBuilder();
        sb.Append(fd.Syntax == "proto3" ? "syntax = \"proto3\";\n" : "syntax = \"proto2\";\n");
        if (!string.IsNullOrEmpty(fd.Package)) sb.Append("package ").Append(fd.Package).Append(";\n");
        var pub = new HashSet<int>(fd.PublicDependencies ?? Array.Empty<int>());
        for (int i = 0; i < fd.Dependencies.Count; i++)
        {
            var d = fd.Dependencies[i];
            if (IsSkippedFile(d)) continue;
            sb.Append("import ").Append(pub.Contains(i) ? "public " : "").Append('"').Append(d).Append("\";\n");
        }
        var pre = string.IsNullOrEmpty(fd.Package) ? "" : fd.Package + ".";
        foreach (var m in fd.MessageTypes) Message(sb, m, "", pre, maps);
        foreach (var e in fd.EnumTypes) Enum(sb, e, "");
        return sb.ToString();
    }

    /// <summary>Map entry messages by full name, so map fields can be folded back to map&lt;k, v&gt;.</summary>
    public static Dictionary<string, (FieldDescriptorProto Key, FieldDescriptorProto Value)> CollectMaps(IEnumerable<FileDescriptorProto> files)
    {
        var maps = new Dictionary<string, (FieldDescriptorProto, FieldDescriptorProto)>(StringComparer.Ordinal);
        void Walk(DescriptorProto m, string pre)
        {
            foreach (var n in m.NestedTypes)
            {
                var full = pre + m.Name + "." + n.Name;
                if (n.Options?.MapEntry == true) maps[full] = (n.Fields[0], n.Fields[1]);
                Walk(n, pre + m.Name + ".");
            }
        }
        foreach (var fd in files)
        {
            var pre = string.IsNullOrEmpty(fd.Package) ? "" : fd.Package + ".";
            foreach (var m in fd.MessageTypes) Walk(m, pre);
        }
        return maps;
    }

    private static string Quote(string s)
    {
        var bs = "\\";
        return "\"" + s.Replace(bs, bs + bs).Replace("\"", bs + "\"").Replace("\n", bs + "n") + "\"";
    }

    private static string TypeName(FieldDescriptorProto f) => f.type switch
    {
        FieldDescriptorProto.Type.TypeDouble => "double",
        FieldDescriptorProto.Type.TypeFloat => "float",
        FieldDescriptorProto.Type.TypeInt64 => "int64",
        FieldDescriptorProto.Type.TypeUint64 => "uint64",
        FieldDescriptorProto.Type.TypeInt32 => "int32",
        FieldDescriptorProto.Type.TypeFixed64 => "fixed64",
        FieldDescriptorProto.Type.TypeFixed32 => "fixed32",
        FieldDescriptorProto.Type.TypeBool => "bool",
        FieldDescriptorProto.Type.TypeString => "string",
        FieldDescriptorProto.Type.TypeBytes => "bytes",
        FieldDescriptorProto.Type.TypeUint32 => "uint32",
        FieldDescriptorProto.Type.TypeSfixed32 => "sfixed32",
        FieldDescriptorProto.Type.TypeSfixed64 => "sfixed64",
        FieldDescriptorProto.Type.TypeSint32 => "sint32",
        FieldDescriptorProto.Type.TypeSint64 => "sint64",
        FieldDescriptorProto.Type.TypeMessage or FieldDescriptorProto.Type.TypeEnum => f.TypeName.TrimStart('.'),
        _ => throw new NotSupportedException($"field {f.Name}: unsupported type {f.type}"),
    };

    private static string Field(FieldDescriptorProto f, string ind, bool inOneof,
        IReadOnlyDictionary<string, (FieldDescriptorProto Key, FieldDescriptorProto Value)> maps)
    {
        if (f.type == FieldDescriptorProto.Type.TypeMessage && maps.TryGetValue(f.TypeName.TrimStart('.'), out var kv))
            return $"{ind}map<{TypeName(kv.Key)}, {TypeName(kv.Value)}> {f.Name} = {f.Number};";
        var opts = new List<string>();
        if (f.ShouldSerializeDefaultValue())
        {
            var d = f.DefaultValue;
            opts.Add("default = " + (f.type is FieldDescriptorProto.Type.TypeString or FieldDescriptorProto.Type.TypeBytes ? Quote(d) : d));
        }
        if (f.Options != null && f.Options.ShouldSerializePacked()) opts.Add("packed = " + (f.Options.Packed ? "true" : "false"));
        if (f.Options != null && f.Options.Deprecated) opts.Add("deprecated = true");
        var o = opts.Count > 0 ? " [" + string.Join(", ", opts) + "]" : "";
        var label = inOneof ? "" : f.label switch
        {
            FieldDescriptorProto.Label.LabelOptional => "optional ",
            FieldDescriptorProto.Label.LabelRequired => "required ",
            FieldDescriptorProto.Label.LabelRepeated => "repeated ",
            _ => throw new NotSupportedException($"field {f.Name}: unsupported label"),
        };
        return $"{ind}{label}{TypeName(f)} {f.Name} = {f.Number}{o};";
    }

    private static void Enum(StringBuilder sb, EnumDescriptorProto e, string ind)
    {
        sb.Append(ind).Append("enum ").Append(e.Name).Append(" {\n");
        if (e.Options != null && e.Options.AllowAlias) sb.Append(ind).Append("  option allow_alias = true;\n");
        foreach (var v in e.Values) sb.Append(ind).Append("  ").Append(v.Name).Append(" = ").Append(v.Number).Append(";\n");
        sb.Append(ind).Append("}\n");
    }

    private static void Message(StringBuilder sb, DescriptorProto m, string ind, string pre,
        IReadOnlyDictionary<string, (FieldDescriptorProto Key, FieldDescriptorProto Value)> maps)
    {
        sb.Append(ind).Append("message ").Append(m.Name).Append(" {\n");
        foreach (var n in m.NestedTypes)
        {
            if (n.Options?.MapEntry == true) continue;
            Message(sb, n, ind + "  ", pre + m.Name + ".", maps);
        }
        foreach (var e in m.EnumTypes) Enum(sb, e, ind + "  ");
        var oneofs = m.OneofDecls.Select(_ => new List<FieldDescriptorProto>()).ToList();
        foreach (var f in m.Fields)
        {
            if (f.ShouldSerializeOneofIndex()) oneofs[f.OneofIndex].Add(f);
            else sb.Append(Field(f, ind + "  ", false, maps)).Append('\n');
        }
        for (int i = 0; i < m.OneofDecls.Count; i++)
        {
            sb.Append(ind).Append("  oneof ").Append(m.OneofDecls[i].Name).Append(" {\n");
            foreach (var f in oneofs[i]) sb.Append(Field(f, ind + "    ", true, maps)).Append('\n');
            sb.Append(ind).Append("  }\n");
        }
        foreach (var r in m.ExtensionRanges)
        {
            int end = r.End <= 536870911 ? r.End - 1 : 536870911;
            sb.Append(ind).Append("  extensions ").Append(r.Start).Append(" to ").Append(end).Append(";\n");
        }
        sb.Append(ind).Append("}\n");
    }
}
