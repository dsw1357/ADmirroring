using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Windows.Input;

namespace Admirroring;

// 키 하나를 화면 한 지점의 터치로 연결한다. 좌표는 영상 기준 0..1.
internal sealed class ClickBinding
{
    public string Key { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public int RepeatMs { get; set; } // 0=normal, 1..60000=toggle auto click
}

// W A S D 가상 스틱. Radius는 영상 높이에 대한 비율이다.
internal sealed class StickBinding
{
    public double X { get; set; } = 0.2;
    public double Y { get; set; } = 0.7;
    public double Radius { get; set; } = 0.15;
}

internal sealed class CameraBinding
{
    public double X { get; set; } = .72;
    public double Y { get; set; } = .45;
    public double Radius { get; set; } = .12;
    public int SwipeMs { get; set; } = 96;
    public bool Invert { get; set; } = true;
    public string Up { get; set; } = "Up";
    public string Down { get; set; } = "Down";
    public string Left { get; set; } = "Left";
    public string Right { get; set; } = "Right";
    public string[] Keys() => new[]{Up, Down, Left, Right};
    public bool Uses(Key k) => Array.Exists(Keys(), s => KeyMapStore.TryParseKey(s ?? "", out var q) && q == k);
    public bool Valid()
    {
        if (!KeyMapData.InRange(X) || !KeyMapData.InRange(Y) || !double.IsFinite(Radius) || Radius < .03 || Radius > .4 || SwipeMs < 32 || SwipeMs > 1000) return false;
        var seen=new HashSet<Key>();
        foreach(var s in Keys()) if(!KeyMapStore.TryParseKey(s ?? "",out var k)||KeyMapStore.Reserved(k)||!seen.Add(k))return false;
        return true;
    }
}

internal sealed class KeyMapData
{
    public int Version { get; set; } = 2;
    public StickBinding? Stick { get; set; }
    public CameraBinding? Camera { get; set; }
    public List<ClickBinding> Clicks { get; set; } = new();

    public static bool IsWasd(Key k) => k is Key.W or Key.A or Key.S or Key.D;

    public int Total() => Clicks.Count + (Stick != null ? 1 : 0) + (Camera != null ? 1 : 0);

    public ClickBinding? Find(Key k) => Clicks.Find(c => c.Key == k.ToString());

    public void SetClick(Key k, double x, double y)
    {
        int repeat=Find(k)?.RepeatMs??0;
        Clicks.RemoveAll(c => c.Key == k.ToString());
        Clicks.Add(new ClickBinding { Key = k.ToString(), X = x, Y = y, RepeatMs=repeat });
    }

    // 스틱 중심을 지정하고, 겹치게 된 W A S D 클릭 설정 수를 돌려준다(삭제됨).
    public int SetStick(double x, double y)
    {
        Stick ??= new StickBinding();
        Stick.X = x;
        Stick.Y = y;
        return Clicks.RemoveAll(c => KeyMapStore.TryParseKey(c.Key, out var k) && IsWasd(k));
    }

    public bool CameraConflicts(CameraBinding c)
    {
        if (!c.Valid()) return true;
        foreach(var name in c.Keys()) {
            KeyMapStore.TryParseKey(name,out var k);
            if (Stick!=null && IsWasd(k) || Find(k)!=null) return true;
        }
        return false;
    }

    // 파일에서 읽은 값을 검증한다. 제외한 항목 수를 돌려준다.
    public int Sanitize()
    {
        int dropped = 0;
        if (Stick != null)
        {
            if (!InRange(Stick.X) || !InRange(Stick.Y)) { Stick = null; dropped++; }
            else Stick.Radius = double.IsFinite(Stick.Radius) ? Math.Clamp(Stick.Radius, 0.03, 0.4) : 0.15;
        }
        Clicks ??= new();
        var seen = new HashSet<Key>();
        dropped += Clicks.RemoveAll(c =>
            c == null || c.Key == null || !KeyMapStore.TryParseKey(c.Key, out var k) || KeyMapStore.Reserved(k)
            || !InRange(c.X) || !InRange(c.Y) || c.RepeatMs<0 || c.RepeatMs>60000 || (Stick != null && IsWasd(k)) || !seen.Add(k));
        if (Camera != null && CameraConflicts(Camera)) { Camera = null; dropped++; }
        Version=2;
        return dropped;
    }

    public static bool InRange(double v) => double.IsFinite(v) && v >= 0 && v <= 1;
}

internal sealed class QtImport
{
    public List<ClickBinding> Clicks { get; } = new();
    public StickBinding? Stick { get; set; }
    public int Unsupported { get; set; }
    public string? Error { get; set; }
}

internal static class KeyMapStore
{
    public static readonly string FilePath = Path.Combine(
        AppStorage.LocalData, "Admirroring", "mapping.json");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    // QtScrcpy 키 이름 중 열거형 이름과 다른 것들
    static readonly Dictionary<string, Key> Alias = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Return"] = Key.Return, ["Enter"] = Key.Return, ["Backspace"] = Key.Back, ["Shift"] = Key.LeftShift,
        ["Control"] = Key.LeftCtrl, ["QuoteLeft"] = Key.OemTilde, ["Minus"] = Key.OemMinus, ["Equal"] = Key.OemPlus,
        ["Comma"] = Key.OemComma, ["Period"] = Key.OemPeriod, ["Slash"] = Key.Oem2, ["Semicolon"] = Key.Oem1,
        ["BracketLeft"] = Key.OemOpenBrackets, ["BracketRight"] = Key.Oem6, ["Backslash"] = Key.Oem5,
        ["Apostrophe"] = Key.OemQuotes, ["PageUp"] = Key.Prior, ["PageDown"] = Key.Next,
    };

    // 편집 기능, 전체 화면, 포커스 이동, 시스템 키는 연결할 수 없다.
    public static bool Reserved(Key k) =>
        k is Key.None or Key.Escape or Key.F11 or Key.Tab or Key.System or Key.LeftAlt or Key.RightAlt
            or Key.LWin or Key.RWin or Key.ImeProcessed or Key.DeadCharProcessed;

    public static bool TryParseKey(string s, out Key key)
    {
        key = Key.None;
        return s.Length > 0 && char.IsLetter(s[0]) && Enum.TryParse(s, false, out key) && Enum.IsDefined(key);
    }

    public static string Name(Key k)
    {
        if (k >= Key.D0 && k <= Key.D9) return ((char)('0' + (k - Key.D0))).ToString();
        return k switch
        {
            Key.Return => "Enter", Key.Back => "Backspace", Key.OemTilde => "`", Key.OemComma => ",",
            Key.OemPeriod => ".", Key.OemMinus => "-", Key.OemPlus => "=",
            _ => k.ToString(),
        };
    }

    public static string Name(string key) => TryParseKey(key, out var k) ? Name(k) : key;

    static string Read(string path)
    {
        if (new FileInfo(path).Length > 4_000_000) throw new IOException("파일이 너무 큽니다.");
        return File.ReadAllText(path);
    }

    public static KeyMapData Load(out string? warning)
    {
        warning = null;
        try
        {
            if (!File.Exists(FilePath)) return new KeyMapData();
            var d = JsonSerializer.Deserialize<KeyMapData>(Read(FilePath), Json) ?? throw new JsonException();
            int dropped = d.Sanitize();
            if (dropped > 0) warning = $"mapping.json에서 올바르지 않은 항목 {dropped}개를 제외했습니다.";
            return d;
        }
        catch (JsonException)
        {
            try { File.Move(FilePath, FilePath + ".bad", true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 보관 실패는 무시 */ }
            warning = "mapping.json이 올바르지 않아 mapping.json.bad로 보관하고 빈 설정으로 시작합니다.";
            return new KeyMapData();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warning = $"키 설정 파일을 읽지 못했습니다: {ex.Message}";
            return new KeyMapData();
        }
    }

    public static bool Save(KeyMapData d, out string? error)
    {
        error = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d, Json));
            File.Move(tmp, FilePath, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"키 설정을 저장하지 못했습니다: {ex.Message}";
            return false;
        }
    }

    // ---- QtScrcpy keyMapNodes 가져오기 (KMT_CLICK, KMT_STEER_WHEEL만 지원) ----

    public static QtImport ImportQtScrcpy(string path)
    {
        var r = new QtImport();
        try
        {
            using var doc = JsonDocument.Parse(Read(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("keyMapNodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            {
                r.Error = "QtScrcpy keyMapNodes 목록을 찾지 못했습니다.";
                return r;
            }
            if (root.TryGetProperty("mouseMoveMap", out var mm) && mm.ValueKind == JsonValueKind.Object) r.Unsupported++;
            foreach (var n in nodes.EnumerateArray())
                if (!ReadNode(n, r)) r.Unsupported++;
        }
        catch (JsonException) { r.Error = "JSON 형식이 올바르지 않습니다."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            r.Error = $"파일을 읽지 못했습니다: {ex.Message}";
        }
        return r;
    }

    static bool ReadNode(JsonElement n, QtImport r)
    {
        if (n.ValueKind != JsonValueKind.Object || Str(n, "type") is not { } type) return false;
        if (n.TryGetProperty("switchMap", out var sw) && sw.ValueKind == JsonValueKind.True) return false;

        if (type == "KMT_CLICK")
        {
            if (Str(n, "key") is not { } ks || !FromQt(ks, out var k) || Reserved(k) || !Pos(n, "pos", out var x, out var y))
                return false;
            r.Clicks.Add(new ClickBinding { Key = k.ToString(), X = x, Y = y });
            return true;
        }
        if (type == "KMT_STEER_WHEEL" && r.Stick == null)
        {
            if (!Pos(n, "centerPos", out var x, out var y)
                || Str(n, "upKey") != "Key_W" || Str(n, "leftKey") != "Key_A"
                || Str(n, "downKey") != "Key_S" || Str(n, "rightKey") != "Key_D") return false;
            double up = Num(n, "upOffset"), down = Num(n, "downOffset");
            double rad = up > 0 && down > 0 ? (up + down) / 2 : Math.Max(up, down);
            r.Stick = new StickBinding { X = x, Y = y, Radius = rad > 0 ? Math.Clamp(rad, 0.03, 0.4) : 0.15 };
            return true;
        }
        return false;
    }

    static string? Str(JsonElement n, string name) =>
        n.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static double Num(JsonElement n, string name) =>
        n.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : 0;

    // name 이름의 {x,y} 객체를 읽는다. 둘 다 0..1이어야 한다.
    static bool Pos(JsonElement n, string name, out double x, out double y)
    {
        x = y = 0;
        if (!n.TryGetProperty(name, out var p)) return false;
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("x", out var px) || !p.TryGetProperty("y", out var py)) return false;
        return px.ValueKind == JsonValueKind.Number && py.ValueKind == JsonValueKind.Number
            && px.TryGetDouble(out x) && py.TryGetDouble(out y) && KeyMapData.InRange(x) && KeyMapData.InRange(y);
    }

    static bool FromQt(string s, out Key key)
    {
        key = Key.None;
        if (!s.StartsWith("Key_", StringComparison.Ordinal)) return false;
        s = s[4..];
        if (Alias.TryGetValue(s, out key)) return true;
        if (s.Length == 1 && char.IsAsciiDigit(s[0])) { key = Key.D0 + (s[0] - '0'); return true; }
        return TryParseKey(s, out key);
    }

    // 현재 설정은 바꾸지 않고, 겹치지 않는 항목만 더한 새 설정을 만든다.
    public static KeyMapData Merge(KeyMapData cur, QtImport imp, out int added, out int skipped)
    {
        var m = new KeyMapData { Stick = cur.Stick, Camera = cur.Camera, Clicks = new List<ClickBinding>(cur.Clicks) };
        added = skipped = 0;
        if (imp.Stick != null)
        {
            bool wasdClick = m.Clicks.Exists(c => TryParseKey(c.Key, out var k) && KeyMapData.IsWasd(k));
            if (m.Stick == null && !wasdClick && !(m.Camera is { } camera && Array.Exists(camera.Keys(), k => TryParseKey(k,out var q) && KeyMapData.IsWasd(q)))) { m.Stick = imp.Stick; added++; }
            else skipped++;
        }
        foreach (var c in imp.Clicks)
        {
            bool conflict = m.Clicks.Exists(x => x.Key == c.Key)
                || (TryParseKey(c.Key, out var k) && ((m.Stick != null && KeyMapData.IsWasd(k)) || m.Camera?.Uses(k)==true));
            if (conflict) skipped++;
            else { m.Clicks.Add(c); added++; }
        }
        return m;
    }
}
