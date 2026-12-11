using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using K = SparkExplorer.Sparkplug.PbValueKind;

namespace SparkExplorer.Sparkplug;

/// <summary>
/// Converts between Sparkplug B payloads and their JSON form (as used by Eclipse Tahu):
/// <code>
/// { "timestamp": 1700000000000, "seq": 0,
///   "metrics": [ { "name": "Temperature", "alias": 1, "timestamp": 1700000000000, "dataType": "Float", "value": 21.5,
///                  "properties": { "engUnit": { "type": "String", "value": "°C" } } } ] }
/// </code>
/// DataSet values are <c>{ "numberOfColumns", "columnNames", "types", "rows" }</c>, Template values
/// <c>{ "version", "templateRef", "isDefinition", "metrics", "parameters" }</c>, array types are JSON arrays,
/// Bytes and File are base64 strings, DateTime is milliseconds since 1970 or an ISO 8601 string.
/// </summary>
public static class SparkplugJson
{
    public sealed class FormatError(string message) : Exception(message);

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonDocumentOptions ReadOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // ---------------- JSON -> payload ----------------

    /// <summary>Parses Sparkplug JSON. A missing payload timestamp (or "now") becomes the current time.</summary>
    /// <exception cref="FormatError">The JSON is not a valid Sparkplug payload; the message says where.</exception>
    public static PbPayload Parse(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json, documentOptions: ReadOptions); }
        catch (JsonException ex) { throw new FormatError("Invalid JSON: " + ex.Message); }
        if (root is not JsonObject o) throw new FormatError("The payload must be a JSON object with a \"metrics\" array.");

        var p = new PbPayload
        {
            Timestamp = o.ContainsKey("timestamp") ? Time(o["timestamp"], "timestamp") : Now(),
            Seq = OptULong(o, "seq", "seq"),
            Uuid = OptString(o, "uuid", "uuid"),
        };
        if (o["body"] is { } body) p.Body = Base64(body, "body");
        foreach (var (m, i) in Items(o, "metrics", "payload").Select((m, i) => (m, i)))
            p.Metrics.Add(ReadMetric(m, $"metrics[{i}]"));
        return p;
    }

    private static ulong Now() => (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static PbMetric ReadMetric(JsonNode? node, string path)
    {
        if (node is not JsonObject o) throw new FormatError($"{path} must be an object.");
        var m = new PbMetric
        {
            Name = OptString(o, "name", path),
            Alias = OptULong(o, "alias", path),
            Timestamp = o.ContainsKey("timestamp") ? Time(o["timestamp"], path + ".timestamp") : null,
            IsHistorical = OptBool(o, "isHistorical", path),
            IsTransient = OptBool(o, "isTransient", path),
            IsNull = OptBool(o, "isNull", path),
        };
        if (m.Name == null && m.Alias == null) throw new FormatError($"{path} needs a \"name\" or an \"alias\".");
        path = m.Name != null ? $"metric \"{m.Name}\"" : $"metric alias {m.Alias}";

        var value = o["value"];
        if (value == null) m.IsNull = true;
        m.Datatype = o["dataType"] is { } dt ? DataType(dt, path + ".dataType") : m.IsNull ? null : Infer(value!, path);
        if (m.Datatype == null) throw new FormatError($"{path} has a null value, so it needs a \"dataType\".");
        if (!m.IsNull) m.Value = ReadValue(value!, m.Datatype.Value, path, ValueSlot.Metric);
        if (o["properties"] is { } props) m.Properties = ReadPropertySet(props, path + ".properties");
        if (o["metadata"] is { } md) m.MetaData = ReadMetaData(md, path + ".metadata");
        return m;
    }

    private enum ValueSlot { Metric, Simple, Property }

    private static PbValue ReadValue(JsonNode v, uint dt, string path, ValueSlot slot)
    {
        switch (dt)
        {
            case SpDataTypes.Int8: return PbValue.OfInt((int)Integer(v, path, sbyte.MinValue, sbyte.MaxValue));
            case SpDataTypes.Int16: return PbValue.OfInt((int)Integer(v, path, short.MinValue, short.MaxValue));
            case SpDataTypes.Int32: return PbValue.OfInt((int)Integer(v, path, int.MinValue, int.MaxValue));
            case SpDataTypes.UInt8: return PbValue.OfInt((uint)Integer(v, path, 0, byte.MaxValue));
            case SpDataTypes.UInt16: return PbValue.OfInt((uint)Integer(v, path, 0, ushort.MaxValue));
            case SpDataTypes.UInt32: return PbValue.OfInt((uint)Integer(v, path, 0, uint.MaxValue));
            case SpDataTypes.Int64: return PbValue.OfLong(Integer(v, path, long.MinValue, long.MaxValue));
            case SpDataTypes.UInt64: return PbValue.OfLong(UInt64(v, path));
            case SpDataTypes.DateTime: return PbValue.OfLong(Time(v, path)!.Value);
            case SpDataTypes.Float: return PbValue.OfFloat((float)Number(v, path));
            case SpDataTypes.Double: return PbValue.OfDouble(Number(v, path));
            case SpDataTypes.Boolean: return PbValue.OfBool(Bool(v, path));
            case SpDataTypes.String or SpDataTypes.Text or SpDataTypes.Uuid: return PbValue.OfString(Str(v, path));
        }
        if (slot == ValueSlot.Simple) throw new FormatError($"{path}: type {SpDataTypes.Name(dt)} is not allowed here.");
        switch (dt)
        {
            case SpDataTypes.PropertySet when slot == ValueSlot.Property:
                return new PbValue { Kind = K.PropertySet, PropertySet = ReadPropertySet(v, path) };
            case SpDataTypes.PropertySetList when slot == ValueSlot.Property:
                if (v is not JsonArray list) throw new FormatError($"{path} must be an array of property sets.");
                return new PbValue { Kind = K.PropertySetList, PropertySetList = list.Select((ps, i) => ReadPropertySet(ps!, $"{path}[{i}]")).ToList() };
        }
        if (slot == ValueSlot.Property) throw new FormatError($"{path}: type {SpDataTypes.Name(dt)} is not allowed in a property.");
        return dt switch
        {
            SpDataTypes.Bytes or SpDataTypes.File => PbValue.OfBytes(Base64(v, path)),
            SpDataTypes.DataSet => PbValue.OfDataSet(ReadDataSet(v, path)),
            SpDataTypes.Template => PbValue.OfTemplate(ReadTemplate(v, path)),
            >= SpDataTypes.Int8Array and <= SpDataTypes.DateTimeArray => PbValue.OfBytes(PackArray(v, dt, path)),
            _ => throw new FormatError($"{path}: unsupported dataType {dt}."),
        };
    }

    private static byte[] PackArray(JsonNode v, uint dt, string path)
    {
        if (v is not JsonArray a) throw new FormatError($"{path} must be a JSON array for type {SpDataTypes.Name(dt)}.");
        var items = a.Select((x, i) => (Node: x ?? throw new FormatError($"{path}[{i}] cannot be null."), Path: $"{path}[{i}]")).ToList();
        switch (dt)
        {
            case SpDataTypes.BooleanArray:
            {
                var b = new byte[4 + (items.Count + 7) / 8];
                BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)items.Count);
                for (var i = 0; i < items.Count; i++)
                    if (Bool(items[i].Node, items[i].Path)) b[4 + (i >> 3)] |= (byte)(0x80 >> (i & 7));
                return b;
            }
            case SpDataTypes.StringArray:
            {
                var sb = new StringBuilder();
                foreach (var (n, p) in items) sb.Append(Str(n, p)).Append('\0');
                return Encoding.UTF8.GetBytes(sb.ToString());
            }
        }

        var size = dt switch
        {
            SpDataTypes.Int8Array or SpDataTypes.UInt8Array => 1,
            SpDataTypes.Int16Array or SpDataTypes.UInt16Array => 2,
            SpDataTypes.Int32Array or SpDataTypes.UInt32Array or SpDataTypes.FloatArray => 4,
            _ => 8,
        };
        var buf = new byte[items.Count * size];
        for (var i = 0; i < items.Count; i++)
        {
            var (n, p) = items[i];
            var s = buf.AsSpan(i * size);
            switch (dt)
            {
                case SpDataTypes.Int8Array: s[0] = unchecked((byte)(sbyte)Integer(n, p, sbyte.MinValue, sbyte.MaxValue)); break;
                case SpDataTypes.UInt8Array: s[0] = (byte)Integer(n, p, 0, byte.MaxValue); break;
                case SpDataTypes.Int16Array: BinaryPrimitives.WriteInt16LittleEndian(s, (short)Integer(n, p, short.MinValue, short.MaxValue)); break;
                case SpDataTypes.UInt16Array: BinaryPrimitives.WriteUInt16LittleEndian(s, (ushort)Integer(n, p, 0, ushort.MaxValue)); break;
                case SpDataTypes.Int32Array: BinaryPrimitives.WriteInt32LittleEndian(s, (int)Integer(n, p, int.MinValue, int.MaxValue)); break;
                case SpDataTypes.UInt32Array: BinaryPrimitives.WriteUInt32LittleEndian(s, (uint)Integer(n, p, 0, uint.MaxValue)); break;
                case SpDataTypes.Int64Array: BinaryPrimitives.WriteInt64LittleEndian(s, Integer(n, p, long.MinValue, long.MaxValue)); break;
                case SpDataTypes.UInt64Array: BinaryPrimitives.WriteUInt64LittleEndian(s, UInt64(n, p)); break;
                case SpDataTypes.FloatArray: BinaryPrimitives.WriteSingleLittleEndian(s, (float)Number(n, p)); break;
                case SpDataTypes.DoubleArray: BinaryPrimitives.WriteDoubleLittleEndian(s, Number(n, p)); break;
                case SpDataTypes.DateTimeArray: BinaryPrimitives.WriteInt64LittleEndian(s, (long)Time(n, p)!.Value); break;
            }
        }
        return buf;
    }

    private static PbDataSet ReadDataSet(JsonNode v, string path)
    {
        if (v is not JsonObject o) throw new FormatError($"{path} must be an object with \"columnNames\", \"types\" and \"rows\".");
        var d = new PbDataSet();
        d.Columns.AddRange(Items(o, "columnNames", path).Select((c, i) => Str(c!, $"{path}.columnNames[{i}]")));
        d.Types.AddRange(Items(o, "types", path).Select((t, i) => DataType(t!, $"{path}.types[{i}]")));
        if (d.Types.Count != d.Columns.Count) throw new FormatError($"{path}: \"types\" must have one entry per column.");
        d.NumOfColumns = OptULong(o, "numberOfColumns", path) ?? (ulong)d.Columns.Count;
        foreach (var (row, r) in Items(o, "rows", path).Select((row, r) => (row, r)))
        {
            if (row is not JsonArray cells || cells.Count != d.Columns.Count)
                throw new FormatError($"{path}.rows[{r}] must be an array with {d.Columns.Count} values.");
            d.Rows.Add(cells.Select((c, i) => c == null ? null : ReadValue(c, d.Types[i], $"{path}.rows[{r}][{i}]", ValueSlot.Simple)).ToList());
        }
        return d;
    }

    private static PbTemplate ReadTemplate(JsonNode v, string path)
    {
        if (v is not JsonObject o) throw new FormatError($"{path} must be a template object.");
        var t = new PbTemplate
        {
            Version = OptString(o, "version", path),
            TemplateRef = OptString(o, "templateRef", path),
            IsDefinition = o.ContainsKey("isDefinition") ? OptBool(o, "isDefinition", path) : null,
        };
        if (o["metrics"] != null)
            foreach (var (m, i) in Items(o, "metrics", path).Select((m, i) => (m, i)))
                t.Metrics.Add(ReadMetric(m, $"{path}.metrics[{i}]"));
        if (o["parameters"] != null)
        {
            foreach (var (pn, i) in Items(o, "parameters", path).Select((pn, i) => (pn, i)))
            {
                var pp = $"{path}.parameters[{i}]";
                if (pn is not JsonObject po) throw new FormatError($"{pp} must be an object.");
                var val = po["value"];
                var type = po["type"] is { } tn ? DataType(tn, pp + ".type") : val != null ? Infer(val, pp) : throw new FormatError($"{pp} needs a \"type\".");
                t.Parameters.Add(new PbParameter
                {
                    Name = OptString(po, "name", pp),
                    Type = type,
                    Value = val == null ? null : ReadValue(val, type, pp, ValueSlot.Simple),
                });
            }
        }
        return t;
    }

    /// <summary>Properties as <c>{ "key": { "type": "String", "value": "x" } }</c> or, with the type inferred, <c>{ "key": "x" }</c>.</summary>
    private static PbPropertySet ReadPropertySet(JsonNode v, string path)
    {
        if (v is not JsonObject o) throw new FormatError($"{path} must be an object of properties.");
        var ps = new PbPropertySet();
        foreach (var (key, node) in o)
        {
            var pp = $"{path}.{key}";
            JsonNode? val;
            uint? type;
            if (node is JsonObject po && (po.ContainsKey("type") || po.ContainsKey("value")))
            {
                val = po["value"];
                type = po["type"] is { } tn ? DataType(tn, pp + ".type") : val != null ? Infer(val, pp) : null;
            }
            else
            {
                val = node;
                type = node is JsonObject ? SpDataTypes.PropertySet : val != null ? Infer(val, pp) : null;
            }
            if (type == null) throw new FormatError($"{pp} has a null value, so it needs a \"type\".");
            ps.Keys.Add(key);
            ps.Values.Add(new PbPropertyValue
            {
                Type = type,
                IsNull = val == null,
                Value = val == null ? null : ReadValue(val, type.Value, pp, ValueSlot.Property),
            });
        }
        return ps;
    }

    private static PbMetaData ReadMetaData(JsonNode v, string path)
    {
        if (v is not JsonObject o) throw new FormatError($"{path} must be an object.");
        return new PbMetaData
        {
            IsMultiPart = o.ContainsKey("isMultiPart") ? OptBool(o, "isMultiPart", path) : null,
            ContentType = OptString(o, "contentType", path),
            Size = OptULong(o, "size", path),
            Seq = OptULong(o, "seq", path),
            FileName = OptString(o, "fileName", path),
            FileType = OptString(o, "fileType", path),
            Md5 = OptString(o, "md5", path),
            Description = OptString(o, "description", path),
        };
    }

    /// <summary>Picks a datatype for a value whose metric gives none.</summary>
    private static uint Infer(JsonNode v, string path) => v.GetValueKind() switch
    {
        JsonValueKind.True or JsonValueKind.False => SpDataTypes.Boolean,
        JsonValueKind.String => SpDataTypes.String,
        JsonValueKind.Number => v.AsValue().TryGetValue<long>(out _) ? SpDataTypes.Int64 : SpDataTypes.Double,
        _ => throw new FormatError($"{path}: add a \"dataType\" for this value."),
    };

    private static uint DataType(JsonNode n, string path)
    {
        if (n.GetValueKind() == JsonValueKind.Number && n.AsValue().TryGetValue<uint>(out var num) && num is >= 1 and <= SpDataTypes.DateTimeArray)
            return num;
        if (n.GetValueKind() == JsonValueKind.String)
        {
            var s = n.GetValue<string>();
            for (uint i = 1; i <= SpDataTypes.DateTimeArray; i++)
                if (string.Equals(SpDataTypes.Name(i), s, StringComparison.OrdinalIgnoreCase)) return i;
        }
        throw new FormatError($"{path}: unknown data type {n.ToJsonString()}. Use a name such as \"Int32\", \"Double\", \"String\" or \"DoubleArray\".");
    }

    // ---------------- JSON primitives ----------------

    private static IEnumerable<JsonNode?> Items(JsonObject o, string key, string path) =>
        o[key] switch
        {
            JsonArray a => a,
            null => throw new FormatError($"{path} needs a \"{key}\" array."),
            _ => throw new FormatError($"{path}.{key} must be an array."),
        };

    private static string? OptString(JsonObject o, string key, string path) => o[key] is { } n ? Str(n, $"{path}.{key}") : null;
    private static ulong? OptULong(JsonObject o, string key, string path) => o[key] is { } n ? UInt64(n, $"{path}.{key}") : null;
    private static bool OptBool(JsonObject o, string key, string path) => o[key] is { } n && Bool(n, $"{path}.{key}");

    private static string Str(JsonNode n, string path) =>
        n.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : throw new FormatError($"{path} must be a string.");

    private static bool Bool(JsonNode n, string path) => n.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new FormatError($"{path} must be true or false."),
    };

    private static double Number(JsonNode n, string path)
    {
        if (n.GetValueKind() == JsonValueKind.Number) return n.GetValue<double>();
        if (n.GetValueKind() == JsonValueKind.String && n.GetValue<string>() is "NaN" or "Infinity" or "-Infinity" && double.TryParse(n.GetValue<string>(), CultureInfo.InvariantCulture, out var d))
            return d;
        throw new FormatError($"{path} must be a number.");
    }

    private static long Integer(JsonNode n, string path, long min, long max)
    {
        if (n.GetValueKind() == JsonValueKind.Number && n.AsValue().TryGetValue<long>(out var v) && v >= min && v <= max) return v;
        throw new FormatError($"{path} must be a whole number from {min} to {max}.");
    }

    private static ulong UInt64(JsonNode n, string path)
    {
        if (n.GetValueKind() == JsonValueKind.Number && n.AsValue().TryGetValue<ulong>(out var v)) return v;
        throw new FormatError($"{path} must be a whole number of 0 or more.");
    }

    /// <summary>Milliseconds since 1970, an ISO 8601 date/time string, or "now".</summary>
    private static ulong? Time(JsonNode? n, string path)
    {
        if (n == null) return null;
        if (n.GetValueKind() == JsonValueKind.String)
        {
            var s = n.GetValue<string>();
            if (s.Equals("now", StringComparison.OrdinalIgnoreCase)) return Now();
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) && d.ToUnixTimeMilliseconds() >= 0)
                return (ulong)d.ToUnixTimeMilliseconds();
            throw new FormatError($"{path}: \"{s}\" is not a date/time. Use milliseconds since 1970, ISO 8601 or \"now\".");
        }
        return UInt64(n, path);
    }

    private static byte[] Base64(JsonNode n, string path)
    {
        if (n is JsonArray a) return a.Select((b, i) => (byte)Integer(b ?? throw new FormatError($"{path}[{i}] cannot be null."), $"{path}[{i}]", 0, 255)).ToArray();
        try { return Convert.FromBase64String(Str(n, path)); }
        catch (FormatException) { throw new FormatError($"{path} must be base64 text or an array of byte values."); }
    }

    // ---------------- payload -> JSON ----------------

    /// <summary>Writes a payload as indented Sparkplug JSON that <see cref="Parse"/> reads back unchanged.</summary>
    public static string Format(PbPayload p) => ToNode(p).ToJsonString(Pretty);

    public static JsonObject ToNode(PbPayload p, bool timestampNow = false)
    {
        var o = new JsonObject();
        if (timestampNow) o["timestamp"] = "now";
        else if (p.Timestamp is { } ts) o["timestamp"] = ts;
        if (p.Seq is { } seq) o["seq"] = seq;
        if (p.Uuid != null) o["uuid"] = p.Uuid;
        if (p.Body != null) o["body"] = Convert.ToBase64String(p.Body);
        o["metrics"] = new JsonArray(p.Metrics.Select(m => (JsonNode)WriteMetric(m)).ToArray());
        return o;
    }

    private static JsonObject WriteMetric(PbMetric m)
    {
        var o = new JsonObject();
        if (m.Name != null) o["name"] = m.Name;
        if (m.Alias is { } a) o["alias"] = a;
        if (m.Timestamp is { } ts) o["timestamp"] = ts;
        var dt = m.Datatype ?? KindType(m.Value);
        if (dt != null) o["dataType"] = SpDataTypes.Name(dt);
        if (m.IsHistorical) o["isHistorical"] = true;
        if (m.IsTransient) o["isTransient"] = true;
        if (m.IsNull || m.Value == null) o["isNull"] = true;
        if (m.MetaData is { } md)
        {
            var mo = new JsonObject();
            if (md.IsMultiPart is { } mp) mo["isMultiPart"] = mp;
            if (md.ContentType != null) mo["contentType"] = md.ContentType;
            if (md.Size is { } size) mo["size"] = size;
            if (md.Seq is { } mseq) mo["seq"] = mseq;
            if (md.FileName != null) mo["fileName"] = md.FileName;
            if (md.FileType != null) mo["fileType"] = md.FileType;
            if (md.Md5 != null) mo["md5"] = md.Md5;
            if (md.Description != null) mo["description"] = md.Description;
            o["metadata"] = mo;
        }
        if (m.Properties != null) o["properties"] = WritePropertySet(m.Properties);
        o["value"] = m.IsNull ? null : WriteValue(m.Value, dt ?? 0);
        return o;
    }

    /// <summary>A datatype matching the protobuf field the value was carried in, for metrics that came without one.</summary>
    private static uint? KindType(PbValue? v) => v?.Kind switch
    {
        K.Int => SpDataTypes.UInt32,
        K.Long => SpDataTypes.UInt64,
        K.Float => SpDataTypes.Float,
        K.Double => SpDataTypes.Double,
        K.Bool => SpDataTypes.Boolean,
        K.String => SpDataTypes.String,
        K.Bytes => SpDataTypes.Bytes,
        K.DataSet => SpDataTypes.DataSet,
        K.Template => SpDataTypes.Template,
        K.PropertySet => SpDataTypes.PropertySet,
        K.PropertySetList => SpDataTypes.PropertySetList,
        _ => null,
    };

    private static JsonNode? WriteValue(PbValue? v, uint dt)
    {
        if (v == null) return null;
        switch (v.Kind)
        {
            case K.DataSet:
            {
                var d = v.DataSet!;
                return new JsonObject
                {
                    ["numberOfColumns"] = d.NumOfColumns ?? (ulong)d.Columns.Count,
                    ["columnNames"] = new JsonArray(d.Columns.Select(c => (JsonNode)c).ToArray()),
                    ["types"] = new JsonArray(d.Types.Select(t => (JsonNode)SpDataTypes.Name(t)).ToArray()),
                    ["rows"] = new JsonArray(d.Rows.Select(r => (JsonNode)new JsonArray(
                        r.Select((c, i) => WriteValue(c, i < d.Types.Count ? d.Types[i] : 0)).ToArray())).ToArray()),
                };
            }
            case K.Template:
            {
                var t = v.Template!;
                var o = new JsonObject();
                if (t.Version != null) o["version"] = t.Version;
                if (t.TemplateRef != null) o["templateRef"] = t.TemplateRef;
                if (t.IsDefinition is { } def) o["isDefinition"] = def;
                o["metrics"] = new JsonArray(t.Metrics.Select(m => (JsonNode)WriteMetric(m)).ToArray());
                if (t.Parameters.Count > 0)
                    o["parameters"] = new JsonArray(t.Parameters.Select(p =>
                    {
                        var po = new JsonObject();
                        if (p.Name != null) po["name"] = p.Name;
                        var type = p.Type ?? KindType(p.Value);
                        if (type != null) po["type"] = SpDataTypes.Name(type);
                        po["value"] = WriteValue(p.Value, type ?? 0);
                        return (JsonNode)po;
                    }).ToArray());
                return o;
            }
            case K.PropertySet: return WritePropertySet(v.PropertySet!);
            case K.PropertySetList: return new JsonArray(v.PropertySetList!.Select(ps => (JsonNode)WritePropertySet(ps)).ToArray());
            case K.Bytes when dt is < SpDataTypes.Int8Array or > SpDataTypes.DateTimeArray:
                return Convert.ToBase64String(v.Bytes ?? Array.Empty<byte>());
            case K.Extension: return null;
        }
        return Plain(SparkplugDecoder.Convert(v, dt));
    }

    /// <summary>Converts a decoded scalar or array to JSON, keeping DateTime as milliseconds so it reads back exactly.</summary>
    private static JsonNode? Plain(object? v) => v switch
    {
        null => null,
        DateTimeOffset d => d.ToUnixTimeMilliseconds(),
        SpArray a => new JsonArray(a.Items.Select(Plain).ToArray()),
        SpBytes b => Convert.ToBase64String(b.Data),
        float f when !float.IsFinite(f) => f.ToString(CultureInfo.InvariantCulture),
        double d when !double.IsFinite(d) => d.ToString(CultureInfo.InvariantCulture),
        sbyte x => x, short x => x, int x => x, long x => x,
        byte x => x, ushort x => x, uint x => x, ulong x => x,
        float x => x, double x => x, bool x => x, string x => x,
        _ => v.ToString(),
    };

    private static JsonObject WritePropertySet(PbPropertySet ps)
    {
        var o = new JsonObject();
        for (var i = 0; i < ps.Keys.Count; i++)
        {
            var pv = i < ps.Values.Count ? ps.Values[i] : null;
            var type = pv?.Type ?? KindType(pv?.Value);
            var po = new JsonObject();
            if (type != null) po["type"] = SpDataTypes.Name(type);
            po["value"] = pv == null || pv.IsNull ? null : WriteValue(pv.Value, type ?? 0);
            o[ps.Keys[i]] = po;
        }
        return o;
    }

    /// <summary>
    /// Sparkplug JSON for a received payload. Metrics that came without a datatype (DATA messages that use
    /// aliases) take the one the decoder learned from the birth certificate.
    /// </summary>
    /// <param name="timestampNow">Write the payload timestamp as "now", so republishing it stamps the current time.</param>
    public static string FromMessage(byte[] payload, SpPayload? decoded, bool timestampNow)
    {
        var raw = SparkplugCodec.Decode(payload);
        if (decoded != null && decoded.Metrics.Count == raw.Metrics.Count)
            for (var i = 0; i < raw.Metrics.Count; i++)
                raw.Metrics[i].Datatype ??= decoded.Metrics[i].DataType;
        return ToNode(raw, timestampNow).ToJsonString(Pretty);
    }

    /// <summary>An example payload to start from.</summary>
    public static string Example() => ToNode(Parse("""
        {
          "timestamp": "now",
          "seq": 0,
          "metrics": [
            { "name": "Temperature", "dataType": "Double", "value": 21.5,
              "properties": { "engUnit": { "type": "String", "value": "°C" } } },
            { "name": "Running", "dataType": "Boolean", "value": true },
            { "name": "Setpoints", "dataType": "Int32Array", "value": [10, 20, 30] }
          ]
        }
        """), timestampNow: true).ToJsonString(Pretty);
}
