using System;

namespace Admirroring
{
    // 1~2초 간격 샘플 기반의 결정적 열/GPU 압력 정책. 상태(tier) 0..3. 지연 대응은 LatencyPolicy가 같은 결정에 합친다.
    internal sealed class AdaptivePolicy
    {
        private const int Keep = 5;                 // 최근 5개(약 10초) 유효 샘플
        private const long GapMs = 5000;            // 이보다 크면 샘플 공백으로 보고 이력 초기화
        private const long EscalateHoldMs = 1500;   // 위험(critical) 외 상승 사이 최소 간격(표본 약 1초 간격 기준)
        private const long RecoverMs = 30000;       // 한 단계 복구에 필요한 연속 양호 시간
        private const double CapSevere = 0.65;      // 이하이면 심각하게 감소
        private const double CapRecover = 0.70;     // 복구 허용 하한 (히스테리시스)

        private readonly double[] _gpu = new double[Keep];
        private readonly int[] _delay = new int[Keep];
        private int _n;
        private long _lastMs = long.MinValue;
        private long _lastChangeMs = long.MinValue / 2;
        private long _goodSince = -1;
        private int _tier;

        public int Tier { get { return _tier; } }

        public int Observe(long ms, double gpuPercent, int thermal, double capRatio, int delayMs, bool fresh)
        {
            // 시간 역행/공백: 이력과 복구 타이머 초기화 (tier는 유지)
            if (_lastMs != long.MinValue && (ms < _lastMs || ms - _lastMs > GapMs))
                ResetHistory();
            _lastMs = ms;

            bool freshOk = fresh && delayMs >= 0;
            if (freshOk) Push(gpuPercent, delayMs);
            else ResetHistory(); // stale/unknown 샘플은 연속성을 끊는다

            int target = 0;
            bool critical = false;

            if (thermal >= 2) target = Math.Max(target, 1);
            if (thermal >= 3) target = Math.Max(target, 2);
            if (thermal >= 4) { target = 3; critical = true; }
            if (capRatio >= 0 && capRatio <= CapSevere) target = Math.Max(target, 1);

            // GPU 단독(지연 미확인) 판단은 하지 않는다: 이력은 fresh 샘플만 담는다.
            if (Recent(3, g: 85, d: -1)) target = Math.Max(target, 1);
            if (Recent(3, g: 90, d: 70)) target = Math.Max(target, 2);
            if (RisingDelay() || PersistentlyDelayed()) target = Math.Max(target, 2);
            if (GpuTrend(thermal)) target = Math.Max(target, 1); // 선제 대응: 열이 있는 상태에서 GPU가 계속 오르는 중

            if (target > _tier)
            {
                if (critical || ms - _lastChangeMs >= EscalateHoldMs)
                {
                    _tier = target;
                    _lastChangeMs = ms;
                }
                _goodSince = -1;
                return _tier;
            }

            if (target > 0)
            {
                // 아직 나쁜 상태: 다운그레이드 금지, 복구 타이머 리셋
                _goodSince = -1;
                return _tier;
            }

            bool good = freshOk && gpuPercent >= 0 && gpuPercent < 75
                && delayMs < 40 && thermal >= 0 && thermal <= 1
                && capRatio >= 0 && capRatio > CapRecover;

            if (!good) { _goodSince = -1; return _tier; }

            if (_goodSince < 0) _goodSince = ms;
            if (_tier > 0 && ms - _goodSince >= RecoverMs)
            {
                _tier--;
                _lastChangeMs = ms;
                _goodSince = ms; // 다음 단계는 다시 30초 필요
            }
            return _tier;
        }

        private void ResetHistory()
        {
            _n = 0;
            _goodSince = -1;
        }

        private void Push(double gpu, int delay)
        {
            if (_n == Keep)
            {
                for (int i = 1; i < Keep; i++) { _gpu[i - 1] = _gpu[i]; _delay[i - 1] = _delay[i]; }
                _n--;
            }
            _gpu[_n] = gpu;
            _delay[_n] = delay;
            _n++;
        }

        // 최근 count개 샘플 모두 gpu>=g 이고 (d>=0이면) delay>=d
        private bool Recent(int count, double g, int d)
        {
            if (_n < count) return false;
            for (int i = _n - count; i < _n; i++)
            {
                if (_gpu[i] < 0 || _gpu[i] < g) return false;
                if (d >= 0 && _delay[i] < d) return false;
            }
            return true;
        }

        // 열 >=1 이고 최근 4개 GPU 표본이 줄지 않으며 +20%p 이상 올라 75% 이상
        private bool GpuTrend(int thermal)
        {
            if (thermal < 1 || _n < 4) return false;
            int b = _n - 4;
            for (int i = b; i < _n; i++) if (_gpu[i] < 0) return false;
            for (int i = b + 1; i < _n; i++) if (_gpu[i] < _gpu[i - 1]) return false;
            return _gpu[_n - 1] >= 75 && _gpu[_n - 1] - _gpu[b] >= 20;
        }

        // 최근 4개 지연이 연속 상승(각 +5ms 이상), 총 +25ms 이상, 마지막 >=60ms
        private bool PersistentlyDelayed() { if (_n < 4) return false; for (int i = _n - 4; i < _n; i++) if (_delay[i] < 70) return false; return true; }
        private bool RisingDelay()
        {
            if (_n < 4) return false;
            int b = _n - 4;
            for (int i = b + 1; i < _n; i++)
                if (_delay[i] - _delay[i - 1] < 5) return false;
            return _delay[_n - 1] >= 60 && _delay[_n - 1] - _delay[b] >= 25;
        }

        public static int SizeFor(int original, int tier)
        {
            if (tier <= 0) return original;
            int cap = tier == 1 ? 1680 : 1280;
            return original <= 0 ? cap : Math.Min(original, cap);
        }

        public static int FpsFor(int original, int tier)
        {
            if (tier <= 1) return original;
            int cap = tier == 2 ? 40 : 30;
            return original <= 0 ? cap : Math.Min(original, cap);
        }

        public static void Check()
        {
            AdaptivePolicy p;

            // GPU 85% fresh 3샘플 -> tier1 (2샘플은 아님)
            p = new AdaptivePolicy();
            Expect(p.Observe(0, 86, 0, 1, 20, true) == 0, "gpu1");
            Expect(p.Observe(2000, 86, 0, 1, 20, true) == 0, "gpu2");
            Expect(p.Observe(4000, 86, 0, 1, 20, true) == 1, "gpu3");

            // 지연 미확인 GPU 단독으로는 트리거 없음
            p = new AdaptivePolicy();
            for (int i = 0; i < 6; i++)
                Expect(p.Observe(i * 2000L, 99, 0, 1, -1, false) == 0, "gpu-only");

            // 90% + 지연 >=70ms 3샘플 -> tier2
            p = new AdaptivePolicy();
            p.Observe(0, 92, 0, 1, 80, true);
            p.Observe(2000, 92, 0, 1, 80, true);
            Expect(p.Observe(4000, 92, 0, 1, 80, true) == 2, "tier2");

            // thermal 즉시 반응
            p = new AdaptivePolicy();
            Expect(p.Observe(0, 10, 2, 1, 10, true) == 1, "thermal2");
            Expect(p.Observe(2000, 10, 4, 1, 10, true) == 3, "thermal4 prompt");

            // 캡 비율 낮음 -> tier1, 알 수 없음은 트리거 아님
            p = new AdaptivePolicy();
            Expect(p.Observe(0, 10, 0, 0.5, 10, true) == 1, "cap");
            p = new AdaptivePolicy();
            Expect(p.Observe(0, 10, 0, -1, 10, true) == 0, "cap unknown");

            // 지속 상승 지연 -> tier2
            p = new AdaptivePolicy();
            p.Observe(0, 50, 0, 1, 30, true);
            p.Observe(2000, 50, 0, 1, 45, true);
            p.Observe(4000, 50, 0, 1, 55, true);
            Expect(p.Observe(6000, 50, 0, 1, 65, true) == 2, "rising delay");

            // 복구: 30초 연속 양호 후 한 단계, 이후 다시 30초
            p = new AdaptivePolicy();
            p.Observe(0, 10, 2, 1, 10, true); // tier1
            long t = 2000;
            int r = 1;
            for (; t < 32000; t += 2000) r = p.Observe(t, 10, 0, 1, 10, true);
            Expect(r == 1, "no early recover");
            Expect(p.Observe(32000, 10, 0, 1, 10, true) == 0, "recover");

            // 미확인(thermal -1)은 복구를 막고 타이머를 리셋
            p = new AdaptivePolicy();
            p.Observe(0, 10, 2, 1, 10, true);
            for (t = 2000; t <= 60000; t += 2000)
                r = p.Observe(t, 10, -1, 1, 10, true);
            Expect(r == 1, "unknown blocks recovery");

            // 나쁜 상태 중 다운그레이드 금지
            p = new AdaptivePolicy();
            p.Observe(0, 10, 3, 1, 10, true); // tier2
            for (t = 2000; t <= 60000; t += 2000)
                r = p.Observe(t, 10, 3, 1, 10, true);
            Expect(r == 2, "no downgrade while bad");

            // 공백은 이력을 초기화
            p = new AdaptivePolicy();
            p.Observe(0, 90, 0, 1, 20, true);
            p.Observe(2000, 90, 0, 1, 20, true);
            Expect(p.Observe(20000, 90, 0, 1, 20, true) == 0, "gap resets");

            // 위험 외 상승은 최소 간격 유지
            p = new AdaptivePolicy();
            p.Observe(0, 10, 2, 1, 10, true); // tier1
            Expect(p.Observe(1000, 10, 3, 1, 10, true) == 1, "hold");
            Expect(p.Observe(2500, 10, 3, 1, 10, true) == 2, "escalate after hold");

            // 선제: 열 있음 + GPU 상승 추세 -> tier1, 열이 없으면 아님
            p = new AdaptivePolicy();
            p.Observe(0, 50, 1, 1, 10, true); p.Observe(1000, 60, 1, 1, 10, true); p.Observe(2000, 70, 1, 1, 10, true);
            Expect(p.Observe(3000, 78, 1, 1, 10, true) == 1, "gpu trend");
            p = new AdaptivePolicy();
            p.Observe(0, 50, 0, 1, 10, true); p.Observe(1000, 60, 0, 1, 10, true); p.Observe(2000, 70, 0, 1, 10, true);
            Expect(p.Observe(3000, 78, 0, 1, 10, true) == 0, "gpu trend needs heat");

            // SizeFor / FpsFor
            Expect(SizeFor(2400, 0) == 2400, "size0");
            Expect(SizeFor(2400, 1) == 1680, "size1");
            Expect(SizeFor(1000, 1) == 1000, "size1 small");
            Expect(SizeFor(2400, 2) == 1280 && SizeFor(2400, 3) == 1280, "size2/3");
            Expect(SizeFor(0, 1) == 1680 && SizeFor(0, 2) == 1280 && SizeFor(0, 3) == 1280, "size unlimited");
            Expect(SizeFor(0, 0) == 0, "size unlimited t0");
            Expect(FpsFor(60, 0) == 60 && FpsFor(60, 1) == 60, "fps0/1");
            Expect(FpsFor(60, 2) == 40 && FpsFor(30, 2) == 30 && FpsFor(0, 2) == 40, "fps2");
            Expect(FpsFor(60, 3) == 30 && FpsFor(24, 3) == 24 && FpsFor(0, 3) == 30, "fps3");

            CheckLatency();
        }

        private static LatencyInput In(long now, int d70 = 0, int d120 = 0, int d250 = 0, int link = 0, int phone = 0,
            int tier = 0, int wt = 0, bool quiet = true, bool video = true, int heat = 0, int qAge = 0, int p95 = 10, int mean = 10, int max = 20)
        {
            return new LatencyInput
            {
                Now = now, Fresh = true, Quiet = quiet, AllowVideo = video, Delay = d70 > 0 ? 100 : 10, Mean = mean, P95 = p95, Max = max,
                D70 = d70, D120 = d120, D250 = d250, QueueAge = qAge, Link = link, Phone = phone, Tier = tier, WifiTier = wt, Heat = heat, Gpu = -1
            };
        }

        private static void Same(int[] a, params int[] b)
        {
            bool ok = a.Length == b.Length;
            for (int i = 0; ok && i < a.Length; i++) ok = a[i] == b[i];
            Expect(ok, "ladder " + string.Join(",", a));
        }

        private static LatencyPolicy Fresh(int size, int fps, int mbps, int baseline)
        {
            var l = new LatencyPolicy(size, fps, mbps);
            l.SetBaseline(baseline);
            return l;
        }

        private static void CheckLatency()
        {
            LatencyPolicy l; LatencyDecision d;

            // 단계 목록: 사용자 상한(0=제한 없음)을 넘지 않는다
            Same(new LatencyPolicy(0, 0, 0).MbpsLevels, 0, 16, 12, 8, 6, 4);
            Same(new LatencyPolicy(0, 0, 10).MbpsLevels, 10, 8, 6, 4);
            Same(new LatencyPolicy(1280, 60, 6).MbpsLevels, 6, 4);
            Same(new LatencyPolicy(0, 60, 3).MbpsLevels, 3);
            Same(new LatencyPolicy(0, 0, 0).FpsLevels, 0, 60, 40, 30);
            Same(new LatencyPolicy(0, 60, 0).FpsLevels, 60, 40, 30);
            Same(Fresh(0, 60, 0, 2400).SizeLevels, 0, 2240, 1920, 1680, 1280);
            Same(Fresh(1920, 60, 0, 2400).SizeLevels, 1920, 1680, 1280);
            Same(Fresh(1280, 60, 0, 1280).SizeLevels, 1280);

            // 링크 지연: 비트레이트 먼저. 키를 누르는 중(Quiet=false)에도 긴급 대응. 한 번에 하나만 전송.
            l = Fresh(0, 60, 0, 2400);
            d = l.Evaluate(In(10000, d70: 600, d120: 500, link: 100, phone: 10, quiet: false));
            Expect(d.Change && d.Mbps == 16 && d.Size == 0 && d.Fps == 60 && !d.Video && !d.Force, "link bitrate first while held");
            Expect(!l.Evaluate(In(10100, d70: 600, d120: 500, link: 100)).Change, "one in flight");
            l.Ack(10200);
            Expect(!l.Evaluate(In(10300, d70: 2000, d120: 2000, link: 100)).Change, "stale duration does not re-escalate");
            d = l.Evaluate(In(10700, d70: 2000, d120: 2000, link: 100));
            Expect(d.Change && d.Mbps == 12, "next bitrate step after settle");

            // 기기 지연/GPU: 크기 먼저, 그다음 FPS. 복구는 FPS부터, 20초 안정 후 한 단계씩, 입력 중에는 하지 않는다.
            l = Fresh(0, 60, 0, 2400);
            d = l.Evaluate(In(10000, d70: 600, d120: 500, link: 10, phone: 100));
            Expect(d.Change && d.Size == 2240 && d.Fps == 60 && d.Mbps == 0 && d.Video, "device size first");
            l.Ack(10100);
            long tt = 10600;
            int[] sz = { 1920, 1680, 1280, 1280 }, fp = { 60, 60, 60, 40 };
            for (int i = 0; i < 4; i++)
            {
                d = l.Evaluate(In(tt, d70: 600, d120: 500, phone: 100));
                Expect(d.Change && d.Size == sz[i] && d.Fps == fp[i], "device ladder " + i);
                l.Ack(tt + 100); tt += 700;
            }
            long c = tt + 1000;
            for (long x = c; x < c + 20000; x += 1000) Expect(!l.Evaluate(In(x)).Change, "calm wait");
            Expect(!l.Evaluate(In(c + 20000, quiet: false)).Change, "no recovery while held");
            d = l.Evaluate(In(c + 20000));
            Expect(d.Change && d.Fps == 60 && d.Size == 1280, "recover fps first");
            l.Ack(c + 20100);
            Expect(!l.Evaluate(In(c + 39000)).Change, "recover needs another stable period");
            d = l.Evaluate(In(c + 40000));
            Expect(d.Change && d.Size == 1680 && d.Fps == 60, "recover size next");

            // 편집 중에는 크기/FPS를 건드리지 않고 비트레이트만
            l = Fresh(0, 60, 0, 2400);
            d = l.Evaluate(In(10000, d70: 600, d120: 500, phone: 100, video: false));
            Expect(d.Change && d.Mbps == 16 && d.Size == 0 && d.Fps == 60 && !d.Video, "editing blocks size/fps only");

            // 열 위험: 즉시 1280/30, 키 입력 중에도. 낮은 열/GPU 단계는 크기만.
            l = Fresh(0, 60, 0, 2400);
            d = l.Evaluate(In(1000, tier: 3, quiet: false));
            Expect(d.Change && d.Size == 1280 && d.Fps == 30 && d.Video, "critical thermal 1280/30");
            l = Fresh(0, 60, 0, 2400);
            d = l.Evaluate(In(1000, tier: 1));
            Expect(d.Change && d.Size == 1920 && d.Fps == 60, "tier1 size only");

            // Wi-Fi 단계도 같은 결정(한 명령)으로 합쳐진다
            l = Fresh(1280, 60, 6, 1280);
            d = l.Evaluate(In(10000, wt: 1));
            Expect(d.Change && d.Size == 1080 && d.Fps == 40 && d.Mbps == 4 && d.Video, "wifi tier in one command");

            // 실패: 상태 유지, 쉬었다가 다시 시도(스팸 금지)
            l = Fresh(0, 60, 0, 2400);
            Expect(l.Evaluate(In(10000, d70: 600, d120: 500, link: 100)).Change, "before fail");
            l.Fail(10050);
            Expect(l.Fails == 1 && l.Size == 0 && l.Mbps == 0, "fail keeps state");
            Expect(!l.Evaluate(In(14000, d70: 600, d120: 500, link: 100)).Change, "fail backoff");
            Expect(l.Evaluate(In(15100, d70: 600, d120: 500, link: 100)).Change, "retry after backoff");

            // 오래된(신선하지 않은) 값으로는 움직이지 않는다
            l = Fresh(0, 60, 0, 2400);
            var st = In(10000, d70: 600, d120: 500, link: 100); st.Fresh = false;
            Expect(!l.Evaluate(st).Change, "stale ignored");

            // 마지막 수단: 더 줄일 단계가 없고 250ms 이상 지속될 때만 강제 재설정, 속도 제한
            l = Fresh(1280, 30, 4, 1280);
            d = l.Evaluate(In(10000, d70: 900, d120: 900, d250: 900));
            Expect(d.Change && d.Force && d.Video && d.Size == 1280 && d.Fps == 30 && d.Mbps == 4, "last resort force");
            l.Ack(10100);
            Expect(!l.Evaluate(In(10800, d70: 900, d120: 900, d250: 900)).Change, "force rate limit");
            Expect(l.Evaluate(In(22200, d70: 900, d120: 900, d250: 900)).Force, "force again after gap");

            // 수동 복원: 지연 단계를 지우고 상한으로 되돌린다(입력 중이어도), 직후 비긴급 하향은 보류
            l = Fresh(0, 60, 0, 2400);
            l.Evaluate(In(10000, d70: 600, d120: 500, phone: 100)); l.Ack(10100);
            l.Restore(11000);
            d = l.Evaluate(In(11100, quiet: false));
            Expect(d.Change && d.Size == 0 && d.Fps == 60 && d.Mbps == 0, "manual restore");
            l.Ack(11200);
            Expect(!l.Reduced, "restored");
            Expect(!l.Evaluate(In(13000, d70: 1500, d120: 100)).Change, "hold after restore");
            Expect(l.Evaluate(In(13000, d70: 1500, d120: 500, link: 100)).Change, "emergency overrides hold");

            // 기준/회전: 예상 긴 변은 기준을 넘지 않는다
            Expect(l.ExpectedLongest(1920) == 1920 && l.ExpectedLongest(0) == 2400 && l.ExpectedLongest(3000) == 2400, "expected longest");
        }

        private static void Expect(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("AdaptivePolicy.Check failed: " + name);
        }
    }
}
