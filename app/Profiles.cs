using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Input;

namespace Admirroring;

// Admirroring 전용 키 설정 파일(.admirroring.json) 내보내기/가져오기. QtScrcpy 가져오기와는 별도다.
public sealed partial class Player
{
    const string ProfileExt = ".admirroring.json", ProfileFilter = "admirroring 키 설정 (*.admirroring.json)|*.admirroring.json";
    const int ProfileMaxBytes = 4 * 1024 * 1024;
    static readonly JsonSerializerOptions ProfileJson = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    static bool ProfileIo(Exception ex) => ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidDataException;
    static InvalidDataException ProfileBad(string why) => new($"올바른 admirroring 키 설정 파일이 아닙니다. ({why})");

    // 파일을 읽고 검증한다. 문제가 있으면 InvalidDataException(또는 IOException)을 던진다.
    internal static KeyMapData ReadProfile(string path)
    {
        using var fs = File.OpenRead(path);
        if (fs.Length > ProfileMaxBytes) throw ProfileBad("파일이 4MB보다 큼");
        var buf = new byte[fs.Length]; fs.ReadExactly(buf);
        return ParseProfile(buf);
    }

    static KeyMapData ParseProfile(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            ProfileShape(root, 0, "version", "stick", "camera", "clicks");
            if (!root.TryGetProperty("version", out var ver) || ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out int v) || v is not (1 or 2)) throw ProfileBad("version이 없거나 지원하지 않음");
            if (!root.TryGetProperty("clicks", out var cs) || cs.ValueKind != JsonValueKind.Array) throw ProfileBad("clicks 없음");
            var d = new KeyMapData();
            if (root.TryGetProperty("stick", out var st))
            {
                ProfileShape(st, 3, "x", "y", "radius");
                d.Stick = new StickBinding { X = ProfileNum(st, "x"), Y = ProfileNum(st, "y"), Radius = ProfileNum(st, "radius") };
                if (d.Stick.Radius is < 0.03 or > 0.4) throw ProfileBad("stick 반지름 범위");
            }
            if (root.TryGetProperty("camera",out var cam))
            {
                if(v!=2)throw ProfileBad("camera requires version 2");
                ProfileShape(cam,9,"x","y","radius","swipeMs","invert","up","down","left","right");
                d.Camera=new CameraBinding {X=ProfileNum(cam,"x"),Y=ProfileNum(cam,"y"),Radius=ProfileNum(cam,"radius"),
                    SwipeMs=cam.GetProperty("swipeMs").GetInt32(),Invert=cam.GetProperty("invert").GetBoolean(),
                    Up=cam.GetProperty("up").GetString()!,Down=cam.GetProperty("down").GetString()!,
                    Left=cam.GetProperty("left").GetString()!,Right=cam.GetProperty("right").GetString()!};
                if(!d.Camera.Valid())throw ProfileBad("camera invalid");
            }
            foreach (var c in cs.EnumerateArray())
            {
                ProfileShape(c, 3, "key", "x", "y", "repeatMs");
                if(v==1 && c.TryGetProperty("repeatMs",out _))throw ProfileBad("repeatMs requires version 2");
                d.Clicks.Add(new ClickBinding { Key = c.GetProperty("key") is { ValueKind: JsonValueKind.String } k ? k.GetString()! : throw ProfileBad("key는 문자열이어야 함"), X = ProfileNum(c, "x"), Y = ProfileNum(c, "y"), RepeatMs=c.TryGetProperty("repeatMs",out var rm)?rm.GetInt32():0 });
            }
            if (d.Sanitize() > 0) throw ProfileBad("잘못되었거나 중복된 항목");
            foreach (var c in d.Clicks) if (KeyMapStore.TryParseKey(c.Key, out var k)) c.Key = k.ToString();   // 별칭(Enter 등)을 정식 이름으로
            if (d.Total() == 0) throw ProfileBad("설정이 비어 있음");
            return d;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException) { throw ProfileBad("JSON 형식 오류"); }
    }

    // 객체의 속성이 모두 허용 목록에 있고 중복이 없으며 need개 이상인지 확인한다.
    static void ProfileShape(JsonElement e, int need, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object) throw ProfileBad("객체가 아님");
        var seen = new HashSet<string>();
        foreach (var p in e.EnumerateObject())
            if (Array.IndexOf(names, p.Name) < 0 || !seen.Add(p.Name)) throw ProfileBad($"알 수 없거나 중복된 항목 '{p.Name}'");
        if (seen.Count < need) throw ProfileBad("항목 부족");
    }

    static double ProfileNum(JsonElement e, string name) =>
        e.GetProperty(name) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var d) ? d : throw ProfileBad($"{name}은 숫자여야 함");

    // 자동 저장 파일(mapping.json)과 그 임시/보관 파일인지 확인한다.
    static bool IsLiveMap(string p) => Array.Exists(new[] { "", ".tmp", ".bad" }, s => string.Equals(Path.GetFullPath(p), Path.GetFullPath(KeyMapStore.FilePath) + s, StringComparison.OrdinalIgnoreCase));

    static string PresetsPath => Path.Combine(AppContext.BaseDirectory,"Presets");
    bool PreparePresets(){
        try{Directory.CreateDirectory(PresetsPath);return true;}
        catch(Exception e)when(ProfileIo(e)){Notify("Presets 폴더를 열 수 없습니다. 쓰기 권한이 있는 곳에 admirroring 폴더를 두세요.");return false;}
    }
    void ExportProfile()
    {
        if (_map.Total() == 0) { Notify("내보낼 키 설정이 없습니다. 먼저 키를 연결하세요."); return; }
        if(!PreparePresets())return;
        var dlg = new Microsoft.Win32.SaveFileDialog { InitialDirectory=PresetsPath,RestoreDirectory=true,Title = "admirroring 키 설정 내보내기", Filter = ProfileFilter, FileName = "admirroring-keymap" + ProfileExt, OverwritePrompt = false };
        if (dlg.ShowDialog(this) != true) return;
        string tmp = "";
        try
        {
            var path = Path.GetFullPath(dlg.FileName);
            if (!path.EndsWith(ProfileExt, StringComparison.OrdinalIgnoreCase)) path += ProfileExt;
            if (IsLiveMap(dlg.FileName) || IsLiveMap(path)) { Notify("자동 저장 파일(mapping.json)은 고를 수 없습니다. 다른 이름으로 저장하세요."); return; }
            if (File.Exists(path) && MessageBox.Show(this, "같은 이름의 파일이 이미 있습니다. 덮어쓸까요?", "admirroring", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            { Notify("내보내기를 취소했습니다."); return; }
            var data = new KeyMapData { Version = 2, Stick = _map.Stick, Camera=_map.Camera, Clicks = _map.Clicks };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, ProfileJson);
            ParseProfile(bytes);   // 나중에 다시 가져올 수 있는 내용인지 확인
            tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, true);
            tmp = "";
            Notify($"키 설정 {data.Total()}개를 내보냈습니다: {path}");
        }
        catch (Exception ex) when (ProfileIo(ex)) { Notify($"내보내지 못했습니다. 기존 파일은 그대로입니다. ({ex.Message})"); }
        finally { if (tmp.Length > 0) try { File.Delete(tmp); } catch (Exception ex) when (ProfileIo(ex)) { /* 정리 실패는 무시 */ } }
    }

    void ImportProfile()
    {
        if(!PreparePresets())return;
        var dlg = new Microsoft.Win32.OpenFileDialog { InitialDirectory=PresetsPath,RestoreDirectory=true,Title = "admirroring 키 설정 가져오기", Filter = ProfileFilter, CheckFileExists = true };
        if (dlg.ShowDialog(this) != true) return;
        KeyMapData incoming;
        try
        {
            if (!dlg.FileName.EndsWith(ProfileExt, StringComparison.OrdinalIgnoreCase)) throw ProfileBad("지원하지 않는 파일 확장자");
            incoming = ReadProfile(dlg.FileName);
        }
        catch (Exception ex) when (ProfileIo(ex)) { Notify($"가져오지 못했습니다. 현재 설정은 그대로입니다. ({ex.Message})"); return; }
        string ask = $"현재 키 설정 {_map.Total()}개를 지우고, 파일의 {incoming.Total()}개로 바꿉니다.\n바꾼 뒤에는 되돌릴 수 없습니다. 계속할까요?";
        if (MessageBox.Show(this, ask, "admirroring", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) { Notify("가져오기를 취소했습니다."); return; }
        if (!KeyMapStore.Save(incoming, out var err)) { Notify($"{err} 현재 설정은 그대로입니다."); return; }   // 저장이 성공해야 교체한다.
        ReleaseInputs(); _armKey = Key.None; _armStick = false; _armCamera=null;
        _map = incoming;
        RefreshList();
        Notify($"키 설정 {incoming.Total()}개를 가져왔습니다.");
    }
}
