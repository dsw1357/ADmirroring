using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// GPU 여유 확보(옵트인은 호출자가 제어). 전면 대상 앱의 GPU 사용률이 높고 지연이 클 때
/// AOSP game mode 의 "현재 모드 번호" 설정만 명시적으로 낮춘다(FPS 40 상한 -> 해상도 배율 단계 하향).
/// - 쓰기는 `cmd game set --mode N --downscale X --fps Y pkg` 한 가지뿐 (reset/전역/루트/재시작 없음).
/// - 변경 전 로컬 JSON 저널에 원본/기대값을 기록하고, 복원은 현재값이 기대값(또는 이미 원본)일 때만 한다.
/// - 모든 adb 호출의 타임아웃은 adb 델리게이트가 책임진다(예외/null = 실패 = 변경 없음).
/// - 변경은 "요청값"이며 게임 재시작 전에는 실제 적용되지 않을 수 있다. 자동 재시작하지 않는다.
/// </summary>
internal sealed class GpuHeadroom
{
    const int DelayMs = 70;      // 이 이상 지연이면 대응 대상
    const int StableTicks = 3;   // 지연 정상 연속 횟수(약 6초) -> 이후 보류 고정
    const int StepMs = 8000;     // 고GPU+고지연 지속 시간당 배율 1단계
    const int CapFps = 40;       // FPS 상한(하한선)
    const string Kgsl = "/sys/class/kgsl/kgsl-3d0/gpubusy";
    static readonly decimal[] Steps = { 0.9m, 0.8m, 0.7m, 0.65m, 0.6m };
    static readonly Stopwatch Clock = Stopwatch.StartNew();

    static readonly Regex PkgRx = new Regex(@"^(?=.{3,255}$)[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z][A-Za-z0-9_]*)+$", RegexOptions.CultureInvariant);
    static readonly Regex SerialRx = new Regex(@"^[A-Za-z0-9._:\-]{1,128}$", RegexOptions.CultureInvariant);
    static readonly Regex ModesRx = new Regex(@"^[ \t]*(?<p>[A-Za-z0-9_.]+) current mode:[ \t]*(?<c>[A-Za-z]+),[ \t]*available game modes:[ \t]*\[(?<a>[^\]\r\n]*)\][ \t]*\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    static readonly Regex CfgRx = new Regex(@"^\s*\[Name:(?<p>[A-Za-z0-9_.]+)\s+Modes:\s*\{(?<b>.*)\}\]\s*$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    // 실기기(Fold7) list-configs 는 레코드 앞에 "<pkg> interventions: " 헤더 한 줄을 붙인다. 맨 앞에서 정확히 한 번만, 줄바꿈(LF/CRLF)으로 끝나야 한다.
    static readonly Regex CfgHdrRx = new Regex(@"\A\s*(?<p>[A-Za-z0-9_.]+)[ \t]+interventions:[ \t]*\r?\n", RegexOptions.CultureInvariant);
    static readonly Regex RecRx = new Regex(@"\G\s*(?<k>\d+)=\[Game Mode:(?<m>\d+),Scaling:(?<s>-?\d+(?:\.\d+)?),Use Angle:(?<a>true|false),Fps:(?<f>-?\d*),Loading Boost Duration:(?<l>-?\d+)\]\s*(?:,\s*|\z)", RegexOptions.CultureInvariant);
    static readonly Regex GpuRx = new Regex(@"^\s*(\d{1,18})\s+(\d{1,18})\s*$", RegexOptions.CultureInvariant);
    static readonly Regex ResRx = new Regex(@"(?:topResumedActivity|mResumedActivity|ResumedActivity)\s*[:=]\s*ActivityRecord\{[0-9a-fA-F]+ u(?<u>\d+) (?<p>[A-Za-z0-9._]+)/", RegexOptions.CultureInvariant);

    struct Cfg
    {
        public decimal Scale;   // -1 = 비활성(disable)
        public int Fps;         // 0 = 기본/비어있음
        public bool Angle;
        public int Boost;
    }

    sealed class St
    {
        public int Mode;
        public Dictionary<int, Cfg> Cfgs;
    }

    sealed class Journal
    {
        public string Serial, Pkg;
        public int Mode;
        public decimal OS, PS, ES;   // 원본 / 직전 기대 / 현재 기대 배율
        public int OF, PF, EF;       // 원본 / 직전 기대 / 현재 기대 FPS
    }

    /// <summary>순수 제어 상태(시간·지연·GPU 입력만으로 동작).</summary>
    sealed class Ctl
    {
        public int Hi, Ok;
        public long HiSince = -1;
        public bool Capped, Hold;

        public void ResetStreak() { Hi = 0; HiSince = -1; }

        /// <returns>0=없음, 1=FPS 상한, 2=배율 1단계 하향</returns>
        public int Observe(bool gpuHigh, int delay, long now)
        {
            if (Hold) return 0;
            if (delay < DelayMs)
            {
                ResetStreak();
                if (Capped && ++Ok >= StableTicks) Hold = true;
                return 0;
            }
            Ok = 0;
            if (!gpuHigh) { ResetStreak(); return 0; }
            Hi++;
            if (HiSince < 0) HiSince = now;
            if (!Capped) return Hi >= 2 ? 1 : 0;
            return now - HiSince >= StepMs ? 2 : 0;
        }

        public void Done(int act, long now)
        {
            if (act == 1) Capped = true;
            HiSince = now;
        }
    }

    readonly Func<string[], Task<string>> _adb;
    readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    volatile string _status = "GPU 여유 확보: 대기";
    string _note, _key, _live;
    int _fail;   // 마지막 ReadStateAsync 실패 사유(Fail* 상수). 게이트로 직렬화되므로 안전.
    Ctl _ctl;

    public GpuHeadroom(Func<string[], Task<string>> adb)
    {
        if (adb == null) throw new ArgumentNullException("adb");
        _adb = adb;
    }

    public string Status { get { return _status; } }

    void S(string m) { _status = m; }
    void Mon(string m) { _status = _note == null ? m : m + " | " + _note; }

    // ───────────────────────── 공개 API ─────────────────────────

    /// <summary>Host 가 2초마다 호출. 실행 중이면 건너뛴다. target 은 호환용으로 무시하고 전면 게임을 자동 감지한다.</summary>
    public Task TickAsync(string serial, string target, int delayMs, bool fresh, bool busy)
    {
        return TickAsync(serial, target, delayMs, fresh, busy, double.NaN);
    }

    /// <summary>
    /// 공유 GPU 표본 버전. gpuPercent 가 NaN 이면 예전처럼 gpubusy 를 직접 읽는다.
    /// NaN 이 아니면 gpubusy 를 읽지 않고(동시 읽기 방지) 이 값을 쓴다: 0~100 = 사용률, 음수 = 알 수 없음(변경 안 함).
    /// </summary>
    public async Task TickAsync(string serial, string target, int delayMs, bool fresh, bool busy, double gpuPercent)
    {
        if (busy || !SerialOk(serial)) return;
        if (!_gate.Wait(0)) return;
        try { await TickCoreAsync(serial, delayMs, fresh, gpuPercent).ConfigureAwait(false); }
        catch (Exception ex) { S("GPU 여유 확보 오류(변경 중단): " + ex.Message); }
        finally { _gate.Release(); }
    }

    /// <summary>원본 복원(현재값이 기대값일 때만). 실패 시 저널이 남아 다음 Tick 에서 재시도.</summary>
    public async Task StopAsync(string serial)
    {
        if (!SerialOk(serial)) return;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _live = null; _ctl = null; _key = null;
            var j = LoadJournal(serial);
            if (j != null) await RestoreAsync(serial, j).ConfigureAwait(false);
            else { _note = null; S("GPU 여유 확보: 중지됨 (변경 사항 없음)"); }
        }
        catch (Exception ex) { S("복원 중 오류(저널 유지, 재시도 예정): " + ex.Message); }
        finally { _gate.Release(); }
    }

    // ───────────────────────── Tick 본체 ─────────────────────────

    async Task TickCoreAsync(string serial, int delayMs, bool fresh, double gpuPercent)
    {
        // 저널 대기분(재연결·실패 후 잔여)은 먼저 복원. 새 동작보다 우선.
        var j = LoadJournal(serial);
        bool live = j != null && _live == Key(serial, j.Pkg);
        if (j != null && !live)
        {
            _live = null; _ctl = null; _key = null;
            await RestoreAsync(serial, j).ConfigureAwait(false);
            return;
        }

        T(ReadUid("package:com.example.game uid:10533\r\n", "com.example.game") == 10533 && ReadUid("package:com.example.game2 uid:10533", "com.example.game") < 0, "game uid");
        T(EffectiveOverride("GameFrameRateOverrides=\n(uid, gameModeOverride, gameDefaultOverride)={10533, 40 0}\nFrameRateOverrides=\n(uid, frameRate)={10533, 30.00 Hz}\n", 10533) == 30.0, "actual fold7 compositor override");
        T(EffectiveOverride("(uid, frameRate)={10533, 30.00 Hz}\n(uid, frameRate)={10533, 40.00 Hz}", 10533) < 0 && EffectiveOverride("(uid, frameRate)={105330, 30.00 Hz}", 10533) < 0, "override ambiguity and UID");
        // 전면 확인은 처리할 일이 있는 tick 에서만 한 번 읽는다(적용 중 저널이 있거나, 새 프레임+지연 높음/상한 후 안정 관찰).
        bool observing = _ctl != null && _ctl.Capped && !_ctl.Hold;
        if (!live && !(fresh && delayMs > 0 && (delayMs >= DelayMs || observing)))
        {
            if (_ctl != null) _ctl.ResetStreak();
            return;
        }

        string fg = await Sh(serial, "dumpsys", "activity", "activities").ConfigureAwait(false);
        if (string.IsNullOrEmpty(fg))
        {
            if (_ctl != null) _ctl.ResetStreak();
            Mon("전면 앱을 확인할 수 없어 변경하지 않음");
            return;
        }
        string target = ParseForeground(fg);

        // 저널의 게임이 더 이상 유일한 전면 게임이 아니면 새 대상을 쓰기 전에 먼저 복원한다.
        if (j != null && target != j.Pkg)
        {
            _live = null; _ctl = null; _key = null;
            await RestoreAsync(serial, j).ConfigureAwait(false);
            return;
        }
        if (target == null)
        {
            _ctl = null; _key = null;
            Mon("전면 게임을 하나로 확인할 수 없어 변경하지 않음");
            return;
        }
        if (!fresh || delayMs <= 0) { if (_ctl != null) _ctl.ResetStreak(); return; }

        string key = Key(serial, target);
        if (_key != key || _ctl == null) { _key = key; _ctl = new Ctl(); }
        var c = _ctl;
        if (c.Hold) return;
        long now = Clock.ElapsedMilliseconds;

        if (delayMs < DelayMs)
        {
            c.Observe(false, delayMs, now);
            if (c.Hold) Mon("지연 안정 — 현재 설정 유지, 중지 시 원복");
            return;
        }

        int g = double.IsNaN(gpuPercent) ? ParseGpu(await Sh(serial, "cat", Kgsl).ConfigureAwait(false)) : PercentLevel(gpuPercent);
        if (g < 0) { c.ResetStreak(); Mon("GPU 사용률 확인 불가 — 변경하지 않음"); return; }

        int act = c.Observe(g == 1, delayMs, now);
        if (act == 0) { Mon(g == 1 ? "GPU 90%↑·지연 높음 — 지속 여부 확인 중" : "GPU 여유 있음 — 변경 없음"); return; }
        await ApplyAsync(serial, target, c, act, now).ConfigureAwait(false);
    }

    async Task ApplyAsync(string serial, string pkg, Ctl c, int act, long now)
    {
        var st = await ReadStateAsync(serial, pkg).ConfigureAwait(false);
        if (st == null) { c.ResetStreak(); Mon(FailText(_fail) + " — 변경하지 않음"); return; }

        Cfg cur = st.Cfgs[st.Mode];
        if (cur.Angle || cur.Boost != -1)
        {
            c.Hold = true;
            Mon("예상 밖 Angle/LoadingBoost 설정 — 변경하지 않음");
            return;
        }

        var j = LoadJournal(serial);
        if (j != null)
        {
            if (j.Pkg != pkg || j.Mode != st.Mode || !Is(cur, j.ES, j.EF))
            {
                // 사용자/외부 변경: 덮어쓰거나 강제 복원하지 않는다.
                c.Hold = true; _live = null; _note = null;
                DeleteJournal(serial);
                S("외부 변경 감지 — 복원·추가 변경 없이 중단");
                return;
            }
        }

        if (!ParseResumed(await Sh(serial, "dumpsys", "activity", "activities").ConfigureAwait(false), pkg)) { c.ResetStreak(); Mon("대상 게임 미확인: 설정 보류"); return; }
        decimal ns; int nf;
        Plan(act, cur.Scale, cur.Fps, out ns, out nf);
        if (ns == cur.Scale && nf == cur.Fps)
        {
            c.Done(act, now);
            Mon(act == 1 ? "FPS 이미 상한 이하 — 유지" : "배율 하한(0.6) 도달 — 유지");
            return;
        }

        // 변경 전 저널 기록(원본·직전기대·현재기대). 실패하면 쓰지 않는다.
        if (j == null)
            j = new Journal { Serial = serial, Pkg = pkg, Mode = st.Mode, OS = cur.Scale, OF = cur.Fps, PS = cur.Scale, PF = cur.Fps };
        else { j.PS = cur.Scale; j.PF = cur.Fps; }
        j.ES = ns; j.EF = nf;
        if (!SaveJournal(j)) { Mon("저널 기록 실패 — 변경하지 않음"); return; }
        _live = Key(serial, pkg);

        await SetAsync(serial, pkg, st.Mode, ns, nf).ConfigureAwait(false);

        var st2 = await ReadStateAsync(serial, pkg).ConfigureAwait(false);
        bool ok = st2 != null && st2.Mode == st.Mode && Is(st2.Cfgs[st.Mode], ns, nf) && OthersSame(st.Cfgs, st2.Cfgs, st.Mode);
        if (ok)
        {
            c.Done(act, now);
            _note = "요청됨(실제 적용 아님, 게임 재시작 필요할 수 있음): FPS "
                    + (nf > 0 ? nf.ToString(CultureInfo.InvariantCulture) : "기본") + ", 배율 " + (ns <= 0 ? "끔" : Fmt(ns));
            // GameManager 값과 합성기 유효 상한을 구분. 실제 렌더 FPS/게임 배율 적용 확인은 아니다.
            string uidText = await Sh(serial, "pm", "list", "packages", "-U", pkg).ConfigureAwait(false);
            int uid = ReadUid(uidText, pkg);
            double hz = uid < 0 ? -1 : EffectiveOverride(await Sh(serial, "dumpsys", "SurfaceFlinger").ConfigureAwait(false), uid);
            _note += hz > 0 ? ", 합성기 유효 제한 " + hz.ToString("0.##", CultureInfo.InvariantCulture) + "Hz" : ", 합성기 제한 미확인";
            Mon(act == 1 ? "FPS 상한 요청" : "해상도 배율 하향 요청");
            return;
        }

        // 검증 불일치: 더 이상 쓰지 않고 가능한 범위만 복원.
        c.Hold = true; _live = null;
        bool others = st2 != null && OthersSame(st.Cfgs, st2.Cfgs, st.Mode);
        await RestoreAsync(serial, j).ConfigureAwait(false);
        if (!others)
            S("검증 불일치: 다른 모드 설정이 예기치 않게 변경됨 — 안전하게 복원할 수 없어 수동 확인 필요");
        else
            S("검증 불일치 — 변경 중단 (" + _status + ")");
    }

    // ───────────────────────── 복원 ─────────────────────────

    async Task<bool> RestoreAsync(string serial, Journal j)
    {
        var state = await ReadStateAsync(serial, j.Pkg).ConfigureAwait(false);
        if (state == null) { S("복원 대기(" + FailText(_fail) + "): 사용자 설정을 바꾸지 않음, 다음 주기에 재시도"); return false; }
        if (state.Mode != j.Mode) { S("게임 모드 변경 또는 확인 불가: 복원 대기, 사용자 설정을 바꾸지 않음"); return false; }
        var cf = state.Cfgs;
        if (cf == null || !cf.ContainsKey(j.Mode)) { S("복원 대기: 기기/설정 확인 불가 — 다음 주기에 재시도"); return false; }

        Cfg cur = cf[j.Mode];
        if (Is(cur, j.OS, j.OF)) { DeleteJournal(serial); _note = null; S("이미 원본 설정 — 복원 불필요"); return true; }
        if (!Is(cur, j.ES, j.EF) && !Is(cur, j.PS, j.PF))
        {
            DeleteJournal(serial); _note = null;
            S("사용자/외부 변경 감지 — 덮어쓰지 않고 복원 생략");
            return true;
        }

        await SetAsync(serial, j.Pkg, j.Mode, j.OS, j.OF).ConfigureAwait(false);
        var afterState = await ReadStateAsync(serial, j.Pkg).ConfigureAwait(false);
        var af = afterState != null && afterState.Mode == j.Mode ? afterState.Cfgs : null;
        if (af != null && af.ContainsKey(j.Mode) && Is(af[j.Mode], j.OS, j.OF))
        {
            DeleteJournal(serial); _note = null;
            if (OthersSame(cf, af, j.Mode)) S("원본 설정 복원 완료 (게임 재시작 후 반영될 수 있음)");
            else S("해당 모드는 복원했으나 다른 모드 설정이 변경됨 — 수동 확인 필요");
            return true;
        }
        S("복원 검증 실패 — 저널 유지, 다음 주기에 재시도");
        return false;
    }

    // ───────────────────────── adb 도우미 ─────────────────────────

    async Task<string> Sh(string serial, params string[] cmd)
    {
        var a = new string[cmd.Length + 3];
        a[0] = "-s"; a[1] = serial; a[2] = "shell";
        Array.Copy(cmd, 0, a, 3, cmd.Length);
        try { return await _adb(a).ConfigureAwait(false); }   // 타임아웃은 adb 함수가 담당
        catch { return null; }
    }

    async Task<Dictionary<int, Cfg>> ReadCfgsAsync(string serial, string pkg)
    {
        return ParseConfigs(await Sh(serial, "cmd", "game", "list-configs", pkg).ConfigureAwait(false), pkg);
    }

    async Task<St> ReadStateAsync(string serial, string pkg)
    {
        int cur; List<int> avail;
        string mt = await Sh(serial, "cmd", "game", "list-modes", pkg).ConfigureAwait(false);
        if (!ParseModes(mt, pkg, out cur, out avail)) { _fail = ModesFail(mt); return null; }
        var cfgs = await ReadCfgsAsync(serial, pkg).ConfigureAwait(false);
        if (cfgs == null) { _fail = FailCfgParse; return null; }
        if (!cfgs.ContainsKey(cur)) { _fail = FailCfgMode; return null; }
        _fail = 0;
        return new St { Mode = cur, Cfgs = cfgs };
    }

    /// <summary>유일한 쓰기 명령: 명시적 숫자 모드.</summary>
    Task SetAsync(string serial, string pkg, int mode, decimal scale, int fps)
    {
        return Sh(serial, "cmd", "game", "set", "--mode", mode.ToString(CultureInfo.InvariantCulture),
                  "--downscale", Fmt(scale), "--fps", fps.ToString(CultureInfo.InvariantCulture), pkg);
    }

    // ───────────────────────── 저널(최소 JSON) ─────────────────────────

    static string JournalPath(string serial)
    {
        string dir = Path.Combine(Admirroring.AppStorage.LocalData, "Admirroring");
        return Path.Combine(dir, "gpu_headroom_" + Regex.Replace(serial, @"[^A-Za-z0-9._\-]", "_") + ".json");
    }

    static Journal LoadJournal(string serial)
    {
        try
        {
            string p = JournalPath(serial);
            if (!File.Exists(p)) return null;
            var j = FromJson(File.ReadAllText(p, Encoding.UTF8));
            return j != null && j.Serial == serial ? j : null;
        }
        catch { return null; }
    }

    static bool SaveJournal(Journal j)
    {
        try
        {
            string p = JournalPath(j.Serial);
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            string tmp = p + ".tmp";
            File.WriteAllText(tmp, ToJson(j), new UTF8Encoding(false));
            File.Copy(tmp, p, true);
            File.Delete(tmp);
            return true;
        }
        catch { return false; }
    }

    static void DeleteJournal(string serial)
    {
        try { File.Delete(JournalPath(serial)); } catch { }
    }

    static string ToJson(Journal j)
    {
        return "{\"v\":\"1\",\"serial\":\"" + j.Serial + "\",\"pkg\":\"" + j.Pkg + "\",\"mode\":\"" + j.Mode.ToString(CultureInfo.InvariantCulture)
            + "\",\"os\":\"" + Fmt(j.OS) + "\",\"of\":\"" + j.OF.ToString(CultureInfo.InvariantCulture)
            + "\",\"ps\":\"" + Fmt(j.PS) + "\",\"pf\":\"" + j.PF.ToString(CultureInfo.InvariantCulture)
            + "\",\"es\":\"" + Fmt(j.ES) + "\",\"ef\":\"" + j.EF.ToString(CultureInfo.InvariantCulture) + "\"}";
    }

    static string Jv(string t, string k)
    {
        var m = Regex.Match(t, "\"" + k + "\"\\s*:\\s*\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    static Journal FromJson(string t)
    {
        if (string.IsNullOrEmpty(t)) return null;
        string ser = Jv(t, "serial"), pkg = Jv(t, "pkg");
        if (!SerialOk(ser) || !ValidPackage(pkg)) return null;
        int mode, of, pf, ef; decimal os, ps, es;
        if (!int.TryParse(Jv(t, "mode"), NumberStyles.None, CultureInfo.InvariantCulture, out mode) || mode < 1 || mode > 4) return null;
        if (!int.TryParse(Jv(t, "of"), NumberStyles.Integer, CultureInfo.InvariantCulture, out of)) return null;
        if (!int.TryParse(Jv(t, "pf"), NumberStyles.Integer, CultureInfo.InvariantCulture, out pf)) return null;
        if (!int.TryParse(Jv(t, "ef"), NumberStyles.Integer, CultureInfo.InvariantCulture, out ef)) return null;
        if (!UnFmt(Jv(t, "os"), out os) || !UnFmt(Jv(t, "ps"), out ps) || !UnFmt(Jv(t, "es"), out es)) return null;
        return new Journal { Serial = ser, Pkg = pkg, Mode = mode, OS = os, OF = of, PS = ps, PF = pf, ES = es, EF = ef };
    }

    // ───────────────────────── 순수 파서/규칙 ─────────────────────────

    public static bool ValidPackage(string s) { return !string.IsNullOrEmpty(s) && PkgRx.IsMatch(s); }
    static int ReadUid(string t, string pkg)
    {
        if (string.IsNullOrEmpty(t) || !ValidPackage(pkg)) return -1;
        var m = Regex.Matches(t, @"^[ \t]*package:" + Regex.Escape(pkg) + @"[ \t]+uid:(\d+)[ \t]*\r?$", RegexOptions.Multiline);
        return m.Count == 1 && int.TryParse(m[0].Groups[1].Value, out int uid) && uid >= 10000 ? uid : -1;
    }
    static double EffectiveOverride(string t, int uid)
    {
        if (string.IsNullOrEmpty(t) || uid < 10000) return -1;
        string pat = @"^[ \t]*\(uid,\s*frameRate\)=\{" + uid.ToString(CultureInfo.InvariantCulture) + @",\s*(\d+(?:\.\d+)?)\s*Hz\}[ \t]*\r?$";
        var ms = Regex.Matches(t, pat, RegexOptions.Multiline | RegexOptions.CultureInvariant);
        double rate = -1;
        foreach (Match m in ms)
        {
            if (!double.TryParse(m.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double hz) || hz <= 0 || hz > 360 || (rate > 0 && Math.Abs(rate - hz) > 0.01)) return -1;
            rate = hz;
        }
        return rate;
    }
    static bool SerialOk(string s) { return !string.IsNullOrEmpty(s) && SerialRx.IsMatch(s); }
    static string Key(string serial, string pkg) { return serial + "|" + pkg; }

    static int ModeNum(string n)
    {
        switch ((n ?? "").Trim().ToLowerInvariant())
        {
            case "standard": return 1;
            case "performance": return 2;
            case "battery": return 3;
            case "custom": return 4;
            default: return 0;
        }
    }

    static decimal Norm(decimal s) { return s <= 0 ? -1m : Math.Round(s, 3); }

    /// <summary>설정 배율 문자열: 비활성=disable, 아니면 소수.</summary>
    static string Fmt(decimal s) { return s <= 0 ? "disable" : s.ToString("0.0##", CultureInfo.InvariantCulture); }

    static bool UnFmt(string t, out decimal s)
    {
        s = -1m;
        if (t == "disable") return true;
        return decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out s) && s > 0;
    }

    static bool Is(Cfg c, decimal scale, int fps)
    {
        return !c.Angle && c.Boost == -1 && c.Scale == Norm(scale) && c.Fps == fps;
    }

    static bool Eq(Cfg a, Cfg b)
    {
        return a.Scale == b.Scale && a.Fps == b.Fps && a.Angle == b.Angle && a.Boost == b.Boost;
    }

    static bool OthersSame(Dictionary<int, Cfg> a, Dictionary<int, Cfg> b, int mode)
    {
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
        {
            if (kv.Key == mode) continue;
            Cfg o;
            if (!b.TryGetValue(kv.Key, out o) || !Eq(kv.Value, o)) return false;
        }
        return true;
    }

    /// <summary>"pkg current mode: performance, available game modes: [standard,performance,custom]"</summary>
    static bool ParseModes(string t, string pkg, out int cur, out List<int> avail)
    {
        cur = 0; avail = null;
        if (string.IsNullOrEmpty(t)) return false;
        var ms = ModesRx.Matches(t);
        if (ms.Count != 1) return false;
        var m = ms[0];
        if (m.Groups["p"].Value != pkg) return false;
        cur = ModeNum(m.Groups["c"].Value);
        if (cur == 0) return false;
        var list = new List<int>();
        foreach (var s in m.Groups["a"].Value.Split(','))
        {
            int n = ModeNum(s);
            if (n == 0) return false;
            if (!list.Contains(n)) list.Add(n);
        }
        if (!list.Contains(cur)) return false;
        avail = list;
        return true;
    }

    // ReadStateAsync 실패 사유: 게임 미지원(list-modes 가 게임 형식이 아님)과 설정 파싱 실패(list-configs)를 구분한다.
    const int FailNone = 0, FailUnreadable = 1, FailUnsupported = 2, FailCfgParse = 3, FailCfgMode = 4;

    /// <summary>list-modes 파싱 실패 분류: 출력 없음=읽기 불가, 그 외(게임 형식 아님/모호/불일치)=미지원.</summary>
    static int ModesFail(string t) { return string.IsNullOrWhiteSpace(t) ? FailUnreadable : FailUnsupported; }

    static string FailText(int f)
    {
        switch (f)
        {
            case FailUnreadable: return "게임 모드 정보를 읽을 수 없음";
            case FailUnsupported: return "전면 앱이 게임 모드 미지원(게임 아님)";
            case FailCfgParse: return "게임 설정(list-configs) 파싱 실패";
            case FailCfgMode: return "현재 모드의 게임 설정을 찾을 수 없음";
            default: return "게임 모드 정보를 확인할 수 없음";
        }
    }

    /// <summary>"[선택: pkg interventions: 줄] [Name:pkg Modes: {1=[Game Mode:1,Scaling:0.7,Use Angle:false,Fps:0,Loading Boost Duration:-1], ...}]"</summary>
    static Dictionary<int, Cfg> ParseConfigs(string t, string pkg)
    {
        if (string.IsNullOrEmpty(t)) return null;
        // 선택적 헤더: 맨 앞의 "<같은 pkg> interventions:" 한 줄만 허용. 다른 pkg/앞쪽 쓰레기/중복 헤더는 거부.
        var h = CfgHdrRx.Match(t);
        if (h.Success)
        {
            if (h.Groups["p"].Value != pkg) return null;
            t = t.Substring(h.Length);
        }
        var m = CfgRx.Match(t);
        if (!m.Success || m.Groups["p"].Value != pkg) return null;
        string b = m.Groups["b"].Value;
        var d = new Dictionary<int, Cfg>();
        int pos = 0;
        while (pos < b.Length)
        {
            var r = RecRx.Match(b, pos);
            if (!r.Success || r.Index != pos) return null;   // 알 수 없는 형식/필드는 거부
            pos = r.Index + r.Length;
            int k, gm, fps = 0, boost; decimal sc;
            if (!int.TryParse(r.Groups["k"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out k)) return null;
            if (!int.TryParse(r.Groups["m"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out gm) || gm != k || k < 1 || k > 4) return null;
            if (!decimal.TryParse(r.Groups["s"].Value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out sc)) return null;
            string f = r.Groups["f"].Value;
            if (f.Length > 0 && (!int.TryParse(f, NumberStyles.Integer, CultureInfo.InvariantCulture, out fps) || fps < 0)) return null;
            if (!int.TryParse(r.Groups["l"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out boost)) return null;
            if (d.ContainsKey(k)) return null;
            d[k] = new Cfg { Scale = Norm(sc), Fps = fps, Angle = r.Groups["a"].Value == "true", Boost = boost };
        }
        return d.Count == 0 ? null : d;
    }

    /// <summary>-1=알 수 없음, 0=90% 미만, 1=90% 이상.</summary>
    static int ParseGpu(string t)
    {
        if (string.IsNullOrEmpty(t)) return -1;
        var m = GpuRx.Match(t);
        if (!m.Success) return -1;
        long busy, total;
        if (!long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out busy)) return -1;
        if (!long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out total)) return -1;
        if (total <= 0 || busy < 0 || busy > total) return -1;
        return (double)busy >= 0.9 * (double)total ? 1 : 0;
    }

    /// <summary>공유 표본(퍼센트): -1=알 수 없음(범위 밖/NaN), 0=90% 미만, 1=90% 이상.</summary>
    static int PercentLevel(double p)
    {
        if (double.IsNaN(p) || p < 0 || p > 100.0) return -1;
        return p >= 90.0 ? 1 : 0;
    }

    /// <summary>모든 resumed 일치가 user 0 의 같은 유효 패키지일 때만 그 패키지를 반환(동일 중복 허용). 없음/모호/다른 user/잘못된 이름은 null.</summary>
    static string ParseForeground(string t)
    {
        if (string.IsNullOrEmpty(t)) return null;
        string found = null;
        foreach (Match m in ResRx.Matches(t))
        {
            string p = m.Groups["p"].Value;
            if (m.Groups["u"].Value != "0" || !ValidPackage(p)) return null;
            if (found == null) found = p;
            else if (found != p) return null;
        }
        return found;
    }

    /// <summary>적용 직전 재확인용: 유일한 전면 게임이 pkg 와 같을 때만 true.</summary>
    static bool ParseResumed(string t, string pkg)
    {
        return ValidPackage(pkg) && ParseForeground(t) == pkg;
    }

    /// <summary>다음 배율: 현재보다 작은 첫 단계(.9 .8 .7 .65 .6). 이미 하한 이하면 현재값 그대로(증가 없음).</summary>
    static decimal NextScale(decimal cur)
    {
        decimal eff = cur <= 0 ? 1.0m : cur;
        foreach (var s in Steps) if (s < eff) return s;
        return cur;
    }

    /// <summary>act 1: FPS 상한(배율은 원본 유지, 낮은 기존 FPS 유지), act 2: 배율 하향(FPS 불변).</summary>
    static void Plan(int act, decimal scale, int fps, out decimal ns, out int nf)
    {
        ns = scale; nf = fps;
        if (act == 1) nf = (fps > 0 && fps < CapFps) ? fps : CapFps;
        else if (act == 2) ns = NextScale(scale);
    }

    // ───────────────────────── 순수 테스트 ─────────────────────────

    static void T(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("GpuHeadroom.Check 실패: " + name);
    }

    public static void Check()
    {
        const string pkg = "com.example.game";
        const string modes = "com.example.game current mode: performance, available game modes: [standard,performance,custom]";
        const string cfgs = "[Name:com.example.game Modes: {1=[Game Mode:1,Scaling:0.7,Use Angle:false,Fps:0,Loading Boost Duration:-1], 2=[Game Mode:2,Scaling:0.7,Use Angle:false,Fps:0,Loading Boost Duration:-1], 4=[Game Mode:4,Scaling:-1.0,Use Angle:false,Fps:0,Loading Boost Duration:-1]}]";

        // 입력 검증
        T(ValidPackage(pkg) && !ValidPackage("com") && !ValidPackage("a.b;rm") && !ValidPackage("") && !ValidPackage(null), "pkg regex");
        T(SerialOk("R3CX1234ABC") && SerialOk("192.168.0.5:5555") && !SerialOk("a b") && !SerialOk(""), "serial regex");

        // list-modes
        int cur; List<int> av;
        T(ParseModes(modes, pkg, out cur, out av) && cur == 2 && av.Count == 3 && av[0] == 1 && av[1] == 2 && av[2] == 4, "modes parse");
        T(!ParseModes(modes, "com.other.app", out cur, out av), "modes wrong pkg");
        T(!ParseModes("garbage", pkg, out cur, out av) && !ParseModes(null, pkg, out cur, out av), "modes garbage");
        T(!ParseModes(modes.Replace("performance,", "turbo,"), pkg, out cur, out av), "modes unknown name");
        T(!ParseModes(modes.Replace("current mode: performance", "current mode: battery"), pkg, out cur, out av), "modes current not available");
        T(ModeNum("standard") == 1 && ModeNum("performance") == 2 && ModeNum("battery") == 3 && ModeNum("custom") == 4 && ModeNum("x") == 0, "mode map");

        // list-configs
        var d = ParseConfigs(cfgs, pkg);
        T(d != null && d.Count == 3, "cfg count");
        T(d[2].Scale == 0.7m && d[2].Fps == 0 && !d[2].Angle && d[2].Boost == -1, "cfg mode2");
        T(d[4].Scale == -1m, "cfg disabled scale");
        T(ParseConfigs(cfgs.Replace("Fps:0,Loading", "Fps:0,Extra:1,Loading"), pkg) == null, "cfg extra field rejected");
        T(ParseConfigs(cfgs.Replace("2=[Game Mode:2", "2=[Game Mode:3"), pkg) == null, "cfg key mismatch rejected");
        T(ParseConfigs(cfgs.Replace("1=[Game Mode:1", "7=[Game Mode:7"), pkg) == null, "cfg unexpected mode rejected");
        T(ParseConfigs(cfgs, "com.other.app") == null && ParseConfigs("nope", pkg) == null, "cfg wrong pkg/format");
        T(Is(d[2], 0.7m, 0) && !Is(d[2], 0.7m, 40) && Is(d[4], -1m, 0), "cfg match");
        T(ParseConfigs(cfgs.Replace("Fps:0,Loading Boost Duration:-1], 2", "Fps:,Loading Boost Duration:-1], 2"), pkg)[1].Fps == 0, "empty fps = 0");

        // 실기기 Fold7 형식: list-modes + 헤더가 붙은 list-configs
        const string kp = "com.kurogame.wutheringwaves.samsung";
        const string foldModes = kp + " current mode: performance, available game modes: [standard,performance,custom]";
        string foldRec = cfgs.Replace(pkg, kp);
        string foldCfg = kp + " interventions: \n" + foldRec;
        T(ParseModes(foldModes, kp, out cur, out av) && cur == 2 && av.Count == 3 && av[2] == 4, "fold7 current mode");
        T(ParseModes(foldModes + "\r\n", kp, out cur, out av) && cur == 2 && ParseModes("  " + foldModes.Replace("mode: perf", "mode:   perf") + " \r\n", kp, out cur, out av) && cur == 2, "fold7 modes crlf/whitespace");
        T(!ParseModes(foldModes, pkg, out cur, out av) && !ParseModes(foldModes + "\n" + foldModes, kp, out cur, out av), "fold7 modes wrong pkg / ambiguous");
        var fd = ParseConfigs(foldCfg, kp);
        T(fd != null && fd.Count == 3 && fd[2].Scale == 0.7m && fd[2].Fps == 0 && !fd[2].Angle && fd[2].Boost == -1 && fd[4].Scale == -1m, "fold7 header sample");
        T(ParseConfigs(foldCfg.Replace("\n", "\r\n") + "\r\n", kp) != null && ParseConfigs(foldCfg + "\n", kp) != null, "fold7 header crlf/lf/trailing newline");
        T(ParseConfigs("  \n" + kp + "  interventions:\t \r\n\r\n  " + foldRec + "  \n", kp) != null, "fold7 header whitespace");
        T(ParseConfigs(foldRec, kp) != null && ParseConfigs(cfgs, pkg) != null, "old bare format still accepted");
        T(ParseConfigs(foldCfg, pkg) == null && ParseConfigs(foldCfg, "com.other.app") == null, "header/record pkg vs requested pkg mismatch");
        T(ParseConfigs(pkg + " interventions: \n" + foldRec, kp) == null, "wrong header package rejected");
        T(ParseConfigs(kp + "x interventions: \n" + foldRec, kp) == null && ParseConfigs("x" + kp + " interventions: \n" + foldRec, kp) == null, "header package must match exactly");
        T(ParseConfigs("garbage\n" + foldCfg, kp) == null && ParseConfigs("garbage\n" + foldRec, kp) == null && ParseConfigs("x " + foldCfg, kp) == null, "leading garbage rejected");
        T(ParseConfigs(kp + " interventions: \n" + kp + " interventions: \n" + foldRec, kp) == null, "duplicate header rejected");
        T(ParseConfigs(kp + " interventions: " + foldRec, kp) == null && ParseConfigs(kp + " interventions:\r" + foldRec, kp) == null, "header must end with line break");
        T(ParseConfigs(kp + " interventions: \n", kp) == null && ParseConfigs(kp + " interventions: \nnope", kp) == null, "header without record rejected");
        T(ParseConfigs(foldCfg + "trailing", kp) == null && ParseConfigs(foldCfg + "\n" + foldRec, kp) == null, "trailing data / second record rejected");
        T(ParseConfigs(foldCfg.Replace("Fps:0,Loading", "Fps:0,Extra:1,Loading"), kp) == null, "header + extra field rejected");
        T(ParseConfigs(foldCfg.Replace("2=[Game Mode:2", "2=[Game Mode:3"), kp) == null && ParseConfigs(foldCfg.Replace("4=[Game Mode:4", "1=[Game Mode:1"), kp) == null, "header + key mismatch / duplicate config rejected");
        T(ParseConfigs(foldCfg.Replace("[Name:" + kp, "[Name:" + pkg), kp) == null, "header + wrong record Name rejected");
        T(ParseConfigs(foldCfg.Replace("Modes: {1=", "Modes: {1=[Game Mode:1,Scaling:0.7,Use Angle:false,Fps:0,Loading Boost Duration:-1], 1="), kp) == null, "header + duplicate key rejected");
        T(ParseConfigs(foldCfg.Substring(0, foldCfg.Length - 2), kp) == null, "header + truncated record rejected");
        T(ParseConfigs("com.android.settings is not of game type", "com.android.settings") == null, "non-game configs rejected");

        // UI 상태 구분: 게임 미지원 vs 설정 파싱 실패
        T(ModesFail("com.android.settings is not of game type") == FailUnsupported && ModesFail(foldModes + "\n" + foldModes) == FailUnsupported && ModesFail(null) == FailUnreadable && ModesFail(" \r\n") == FailUnreadable, "fail classify");
        T(FailText(FailUnsupported) != FailText(FailCfgParse) && FailText(FailCfgParse) != FailText(FailCfgMode) && FailText(FailUnreadable) != FailText(FailUnsupported) && FailText(FailNone).Length > 0, "fail texts distinct");

        // GPU
        T(ParseGpu("100 100") == 1 && ParseGpu("90 100\n") == 1 && ParseGpu("89 100") == 0 && ParseGpu("0 100") == 0, "gpu thresholds");
        T(ParseGpu("5 3") == -1 && ParseGpu("0 0") == -1 && ParseGpu("x") == -1 && ParseGpu("-1 5") == -1 && ParseGpu(null) == -1, "gpu invalid");

        T(PercentLevel(90.0) == 1 && PercentLevel(100) == 1 && PercentLevel(89.9) == 0 && PercentLevel(0) == 0, "shared gpu thresholds");
        T(PercentLevel(-1) == -1 && PercentLevel(100.5) == -1 && PercentLevel(double.NaN) == -1, "shared gpu invalid");

        // 전면 확인
        const string fg = "  topResumedActivity=ActivityRecord{1a2b3c u0 com.example.game/.Main t12}\n  mResumedActivity: ActivityRecord{1a2b3c u0 com.example.game/.Main t12}";
        T(ParseResumed(fg, pkg), "resumed ok");
        T(!ParseResumed(fg, "com.other.app"), "resumed other target");
        T(!ParseResumed(fg + "\n  ResumedActivity: ActivityRecord{9f u0 com.other.app/.A t3}", pkg), "resumed other package present");
        T(!ParseResumed(fg.Replace(" u0 ", " u10 "), pkg) && !ParseResumed("mResumedActivity: null", pkg), "resumed user/null");

        // 자동 전면 게임 감지(순수 파서, ADB 없음)
        T(ParseForeground(fg) == pkg, "detect duplicate same");
        T(ParseForeground(fg + "\n  ResumedActivity: ActivityRecord{9f u0 com.other.app/.A t3}") == null, "detect ambiguous");
        T(ParseForeground(fg.Replace(" u0 ", " u10 ")) == null && ParseForeground(fg + "\n  ResumedActivity: ActivityRecord{9f u10 com.example.game/.A t3}") == null, "detect invalid user");
        T(ParseForeground("topResumedActivity=ActivityRecord{1a u0 shell/.A t1}") == null && ParseForeground("topResumedActivity=ActivityRecord{1a u0 1bad.pkg/.A t1}") == null, "detect invalid package");
        T(ParseForeground("") == null && ParseForeground(null) == null && ParseForeground("mResumedActivity: null") == null, "detect empty");
        T(!ParseModes("com.android.settings is not of game type", "com.android.settings", out cur, out av), "modes non-game");

        // 배율 단계·하한·증가 금지
        decimal s = -1m;
        decimal[] expect = { 0.9m, 0.8m, 0.7m, 0.65m, 0.6m, 0.6m };
        foreach (var e in expect) { s = NextScale(s); T(s == e, "scale step " + e); }
        T(NextScale(0.7m) == 0.65m && NextScale(0.62m) == 0.6m, "scale mid steps");
        T(NextScale(0.5m) == 0.5m && NextScale(0.6m) == 0.6m, "scale no increase");
        decimal ns; int nf;
        Plan(1, 0.7m, 0, out ns, out nf); T(ns == 0.7m && nf == 40, "cap keeps scale");
        Plan(1, -1m, 30, out ns, out nf); T(ns == -1m && nf == 30, "cap never raises fps");
        Plan(1, 0.7m, 60, out ns, out nf); T(nf == 40, "cap lowers 60");
        Plan(2, 0.7m, 40, out ns, out nf); T(ns == 0.65m && nf == 40, "scale step keeps fps");
        T(Fmt(-1m) == "disable" && Fmt(0.7m) == "0.7" && Fmt(0.65m) == "0.65" && Fmt(0.6m) == "0.6", "scale format");

        // 제어 상태기계
        var c = new Ctl();
        T(c.Observe(true, 80, 0) == 0, "first sample no action");
        T(c.Observe(false, 80, 2000) == 0 && c.Hi == 0, "gpu dip resets streak");
        T(c.Observe(true, 80, 4000) == 0, "streak restarts");
        T(c.Observe(true, 69, 6000) == 0 && c.Hi == 0, "delay below 70 resets");
        T(c.Observe(true, 70, 8000) == 0 && c.Observe(true, 70, 10000) == 1, "two high samples and delay>=70 -> cap");
        T(c.Observe(true, 70, 12000) == 1, "cap repeats until Done");
        c.Done(1, 12000);
        T(c.Capped && c.Observe(true, 90, 14000) == 0 && c.Observe(true, 90, 19000) == 0, "no step before 8s");
        T(c.Observe(true, 90, 20000) == 2, "step at >=8s");
        c.Done(2, 20000);
        T(c.Observe(true, 90, 22000) == 0 && c.Observe(true, 90, 28000) == 2, "next step needs another 8s");
        T(c.Observe(true, 60, 30000) == 0 && c.Observe(true, 60, 32000) == 0 && !c.Hold, "stable ticks 1-2");
        T(c.Observe(true, 60, 34000) == 0 && c.Hold, "stable delay holds");
        T(c.Observe(true, 200, 99000) == 0, "hold persists until stop");

        // 저널 왕복
        var j = new Journal { Serial = "R3CX1234ABC", Pkg = pkg, Mode = 2, OS = 0.7m, OF = 0, PS = 0.7m, PF = 0, ES = -1m, EF = 40 };
        var j2 = FromJson(ToJson(j));
        T(j2 != null && j2.Serial == j.Serial && j2.Pkg == pkg && j2.Mode == 2 && j2.OS == 0.7m && j2.OF == 0 && j2.ES == -1m && j2.EF == 40, "journal roundtrip");
        T(FromJson("{}") == null && FromJson(null) == null && FromJson(ToJson(j).Replace("\"mode\":\"2\"", "\"mode\":\"9\"")) == null, "journal invalid");
    }
}
