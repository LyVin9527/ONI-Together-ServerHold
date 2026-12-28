#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Host-private checkpoint barrier metadata stored beside checkpoints as <c>&lt;checkpoint&gt;.sav.barrier.json</c>
    /// (UTF-8 without BOM). Never sent over the Protocol 40 wire and never alters <see cref="CheckpointTimelineMeta"/>.
    /// Field names match both the Stage 1 architecture spec and <c>tools/web-panel/server/src/sidecars.ts</c>.
    /// </summary>
    public sealed class BarrierSidecarMeta
    {
        public const int CurrentVersion = 1;
        public const string SidecarSuffix = ".barrier.json";
        public static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public int Version { get; set; } = CurrentVersion;
        public string CheckpointId { get; set; } = string.Empty;
        public string ColonyGuid { get; set; } = string.Empty;
        public string BranchId { get; set; } = "main";
        public string BarrierReason { get; set; } = "None";
        public string ActorPlayerKey { get; set; } = string.Empty;
        public List<int> AffectedWorldIds { get; set; } = new List<int>();
        public long UtcTicks { get; set; }
        public double GameTime { get; set; }
        public long EpochId { get; set; }
        public long EventSeq { get; set; }
        public int TopologyRevision { get; set; }
        public string Coverage { get; set; } = "Partial";
        public bool CoverageGap { get; set; }
        public string CoverageGapReason { get; set; } = string.Empty;
        public Dictionary<string, long> OfflineFloors { get; set; } = new Dictionary<string, long>(StringComparer.Ordinal);
        public Dictionary<int, int> KnownDupeBirthWorlds { get; set; } = new Dictionary<int, int>();

        public static string SidecarPathFor(string savePath) => savePath + SidecarSuffix;

        public static string StemSidecarPathFor(string savePath)
        {
            if (savePath.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))
                return savePath.Substring(0, savePath.Length - 4) + SidecarSuffix;
            return savePath + SidecarSuffix;
        }

        public string ToJson()
        {
            var sb = new StringBuilder(512);
            sb.Append('{');
            sb.Append("\"version\":").Append(Version);
            sb.Append(",\"checkpointId\":"); AppendJsonString(sb, CheckpointId);
            sb.Append(",\"colonyGuid\":"); AppendJsonString(sb, ColonyGuid);
            sb.Append(",\"branchId\":"); AppendJsonString(sb, BranchId);
            sb.Append(",\"barrierReason\":"); AppendJsonString(sb, BarrierReason);
            // Mirror "reason" for Web Panel readCheckpointBarrierMeta() compatibility.
            sb.Append(",\"reason\":"); AppendJsonString(sb, BarrierReason);
            sb.Append(",\"actorPlayerKey\":"); AppendJsonString(sb, ActorPlayerKey);

            sb.Append(",\"affectedWorldIds\":[");
            if (AffectedWorldIds != null)
            {
                for (int i = 0; i < AffectedWorldIds.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(AffectedWorldIds[i].ToString(CultureInfo.InvariantCulture));
                }
            }
            sb.Append(']');

            sb.Append(",\"utcTicks\":").Append(UtcTicks.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"gameTime\":").Append(FormatDouble(GameTime));
            sb.Append(",\"epochId\":").Append(EpochId.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"eventSeq\":").Append(EventSeq.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"topologyRevision\":").Append(TopologyRevision.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"coverage\":"); AppendJsonString(sb, CoverageGap ? "Gap" : (string.IsNullOrEmpty(Coverage) ? "Partial" : Coverage));
            sb.Append(",\"coverageGap\":").Append(CoverageGap ? "true" : "false");
            sb.Append(",\"coverageGapReason\":"); AppendJsonString(sb, CoverageGapReason);

            sb.Append(",\"offlineFloors\":{");
            if (OfflineFloors != null && OfflineFloors.Count > 0)
            {
                var keys = new List<string>(OfflineFloors.Keys);
                keys.Sort(StringComparer.Ordinal);
                for (int i = 0; i < keys.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendJsonString(sb, keys[i]);
                    sb.Append(':').Append(OfflineFloors[keys[i]].ToString(CultureInfo.InvariantCulture));
                }
            }
            sb.Append('}');

            sb.Append(",\"knownDupeBirthWorlds\":{");
            if (KnownDupeBirthWorlds != null && KnownDupeBirthWorlds.Count > 0)
            {
                var ids = new List<int>(KnownDupeBirthWorlds.Keys);
                ids.Sort();
                for (int i = 0; i < ids.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendJsonString(sb, ids[i].ToString(CultureInfo.InvariantCulture));
                    sb.Append(':').Append(KnownDupeBirthWorlds[ids[i]].ToString(CultureInfo.InvariantCulture));
                }
            }
            sb.Append('}');

            sb.Append('}');
            return sb.ToString();
        }

        public static bool TryParseJson(string? raw, out BarrierSidecarMeta? meta)
        {
            meta = null;
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            try
            {
                string text = StripUtf8Bom(raw!);
                var parser = new MiniJsonParser(text);
                if (!(parser.ParseValue() is Dictionary<string, object?> obj))
                    return false;

                var result = new BarrierSidecarMeta
                {
                    Version = ReadInt(obj, "version", CurrentVersion),
                    CheckpointId = ReadString(obj, "checkpointId"),
                    ColonyGuid = ReadString(obj, "colonyGuid"),
                    BranchId = ReadString(obj, "branchId", "main"),
                    BarrierReason = ReadString(obj, "barrierReason", ReadString(obj, "reason", "None")),
                    ActorPlayerKey = ReadString(obj, "actorPlayerKey"),
                    UtcTicks = ReadLong(obj, "utcTicks", 0L),
                    GameTime = ReadDouble(obj, "gameTime", 0.0),
                    EpochId = ReadLong(obj, "epochId", 0L),
                    EventSeq = ReadLong(obj, "eventSeq", 0L),
                    TopologyRevision = ReadInt(obj, "topologyRevision", 0),
                    Coverage = ReadString(obj, "coverage", "Partial"),
                    CoverageGap = ReadBool(obj, "coverageGap", false),
                    CoverageGapReason = ReadString(obj, "coverageGapReason"),
                };

                if (obj.TryGetValue("affectedWorldIds", out var wObj) && wObj is List<object?> wList)
                {
                    for (int i = 0; i < wList.Count; i++)
                    {
                        if (TryConvertLong(wList[i], out long wid))
                            result.AffectedWorldIds.Add((int)wid);
                    }
                }

                if (obj.TryGetValue("offlineFloors", out var ofObj) && ofObj is Dictionary<string, object?> ofDict)
                {
                    foreach (var kv in ofDict)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && TryConvertLong(kv.Value, out long ticks))
                            result.OfflineFloors[kv.Key] = ticks;
                    }
                }

                if (obj.TryGetValue("knownDupeBirthWorlds", out var dbObj) && dbObj is Dictionary<string, object?> dbDict)
                {
                    foreach (var kv in dbDict)
                    {
                        if (int.TryParse(kv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int dupeId)
                            && TryConvertLong(kv.Value, out long wid))
                        {
                            result.KnownDupeBirthWorlds[dupeId] = (int)wid;
                        }
                    }
                }

                meta = result;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void SaveSidecar(string savePath, BarrierSidecarMeta meta)
        {
            if (string.IsNullOrEmpty(savePath) || meta == null)
                return;
            string sidecarPath = SidecarPathFor(savePath);
            string? dir = Path.GetDirectoryName(sidecarPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string tmp = sidecarPath + ".tmp";
            string json = meta.ToJson();
            File.WriteAllText(tmp, json, Utf8NoBom);
            if (File.Exists(sidecarPath))
                File.Delete(sidecarPath);
            File.Move(tmp, sidecarPath);
        }

        public static bool TryLoadSidecar(string savePath, out BarrierSidecarMeta? meta)
        {
            meta = null;
            if (string.IsNullOrEmpty(savePath))
                return false;
            foreach (string candidate in new[] { SidecarPathFor(savePath), StemSidecarPathFor(savePath) })
            {
                if (!File.Exists(candidate))
                    continue;
                try
                {
                    string raw = File.ReadAllText(candidate, Encoding.UTF8);
                    if (TryParseJson(raw, out meta) && meta != null)
                        return true;
                }
                catch
                {
                    // malformed barrier sidecar ignored cleanly
                }
            }
            return false;
        }

        public static void DeleteSidecars(string savePath)
        {
            if (string.IsNullOrEmpty(savePath))
                return;
            foreach (string candidate in new[] { SidecarPathFor(savePath), StemSidecarPathFor(savePath) })
            {
                try
                {
                    if (File.Exists(candidate))
                        File.Delete(candidate);
                }
                catch
                {
                }
            }
        }

        internal static string StripUtf8Bom(string text) =>
            text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;

        internal static string FormatDouble(double value) =>
            double.IsNaN(value) || double.IsInfinity(value)
                ? "0"
                : value.ToString("R", CultureInfo.InvariantCulture);

        internal static void AppendJsonString(StringBuilder sb, string? value)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(value))
            {
                for (int i = 0; i < value!.Length; i++)
                {
                    char c = value[i];
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20)
                                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            else
                                sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        internal static string ReadString(Dictionary<string, object?> obj, string key, string fallback = "") =>
            obj.TryGetValue(key, out var v) && v is string s ? s : fallback;

        internal static bool ReadBool(Dictionary<string, object?> obj, string key, bool fallback = false) =>
            obj.TryGetValue(key, out var v) && v is bool b ? b : fallback;

        internal static int ReadInt(Dictionary<string, object?> obj, string key, int fallback = 0) =>
            obj.TryGetValue(key, out var v) && TryConvertLong(v, out long l) ? (int)l : fallback;

        internal static long ReadLong(Dictionary<string, object?> obj, string key, long fallback = 0L) =>
            obj.TryGetValue(key, out var v) && TryConvertLong(v, out long l) ? l : fallback;

        internal static double ReadDouble(Dictionary<string, object?> obj, string key, double fallback = 0.0)
        {
            if (!obj.TryGetValue(key, out var v) || v == null)
                return fallback;
            if (v is double d) return d;
            if (v is long l) return l;
            if (v is int i) return i;
            return fallback;
        }

        internal static bool TryConvertLong(object? v, out long result)
        {
            result = 0L;
            if (v is long l) { result = l; return true; }
            if (v is int i) { result = i; return true; }
            if (v is double d && !double.IsNaN(d) && !double.IsInfinity(d)) { result = (long)d; return true; }
            return false;
        }

        /// <summary>Minimal, strict, framework-free JSON parser (netstandard2.1 + net8.0 compatible).</summary>
        internal sealed class MiniJsonParser
        {
            private readonly string _text;
            private int _pos;

            public MiniJsonParser(string text) => _text = text;

            public object? ParseValue()
            {
                SkipWs();
                if (_pos >= _text.Length)
                    throw new FormatException("Unexpected end of JSON");
                char c = _text[_pos];
                if (c == '{') return ParseObject();
                if (c == '[') return ParseArray();
                if (c == '"') return ParseString();
                if (c == 't') { ExpectLiteral("true"); return true; }
                if (c == 'f') { ExpectLiteral("false"); return false; }
                if (c == 'n') { ExpectLiteral("null"); return null; }
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                throw new FormatException($"Unexpected char '{c}' at {_pos}");
            }

            private Dictionary<string, object?> ParseObject()
            {
                _pos++; // '{'
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                SkipWs();
                if (_pos < _text.Length && _text[_pos] == '}') { _pos++; return dict; }
                while (true)
                {
                    SkipWs();
                    string key = ParseString();
                    SkipWs();
                    if (_pos >= _text.Length || _text[_pos] != ':')
                        throw new FormatException($"Expected ':' at {_pos}");
                    _pos++;
                    dict[key] = ParseValue();
                    SkipWs();
                    if (_pos >= _text.Length)
                        throw new FormatException("Unterminated object");
                    if (_text[_pos] == '}') { _pos++; return dict; }
                    if (_text[_pos] != ',')
                        throw new FormatException($"Expected ',' at {_pos}");
                    _pos++;
                }
            }

            private List<object?> ParseArray()
            {
                _pos++; // '['
                var list = new List<object?>();
                SkipWs();
                if (_pos < _text.Length && _text[_pos] == ']') { _pos++; return list; }
                while (true)
                {
                    list.Add(ParseValue());
                    SkipWs();
                    if (_pos >= _text.Length)
                        throw new FormatException("Unterminated array");
                    if (_text[_pos] == ']') { _pos++; return list; }
                    if (_text[_pos] != ',')
                        throw new FormatException($"Expected ',' at {_pos}");
                    _pos++;
                }
            }

            private string ParseString()
            {
                if (_pos >= _text.Length || _text[_pos] != '"')
                    throw new FormatException($"Expected '\"' at {_pos}");
                _pos++;
                var sb = new StringBuilder();
                while (_pos < _text.Length)
                {
                    char c = _text[_pos++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\')
                    {
                        if (_pos >= _text.Length) throw new FormatException("Unterminated escape");
                        char esc = _text[_pos++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_pos + 4 > _text.Length) throw new FormatException("Bad unicode escape");
                                int code = int.Parse(_text.Substring(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                                _pos += 4;
                                sb.Append((char)code);
                                break;
                            default: throw new FormatException($"Invalid escape \\{esc}");
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                throw new FormatException("Unterminated string");
            }

            private object ParseNumber()
            {
                int start = _pos;
                bool isFloat = false;
                if (_text[_pos] == '-') _pos++;
                while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
                if (_pos < _text.Length && _text[_pos] == '.')
                {
                    isFloat = true;
                    _pos++;
                    while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
                }
                if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
                {
                    isFloat = true;
                    _pos++;
                    if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                    while (_pos < _text.Length && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
                }
                string slice = _text.Substring(start, _pos - start);
                if (!isFloat && long.TryParse(slice, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    return l;
                return double.Parse(slice, NumberStyles.Float, CultureInfo.InvariantCulture);
            }

            private void ExpectLiteral(string literal)
            {
                if (_pos + literal.Length > _text.Length || string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
                    throw new FormatException($"Expected '{literal}' at {_pos}");
                _pos += literal.Length;
            }

            private void SkipWs()
            {
                while (_pos < _text.Length && (_text[_pos] == ' ' || _text[_pos] == '\t' || _text[_pos] == '\r' || _text[_pos] == '\n'))
                    _pos++;
            }
        }
    }
}
