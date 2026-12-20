using System;

namespace Admirroring
{
    // 2초 간격 샘플 기반의 결정적 적응 정책. 상태(tier) 0..3.
    internal sealed class AdaptivePolicy
    {
        private const int Keep = 5;                 // 최근 5개(약 10초) 유효 샘플
        private const long GapMs = 5000;            // 이보다 크면 샘플 공백으로 보고 이력 초기화
        private const long EscalateHoldMs = 6000;   // 위험(critical) 외 상승 사이 최소 간격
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
            Expect(p.Observe(2000, 10, 3, 1, 10, true) == 1, "hold");
            Expect(p.Observe(6000, 10, 3, 1, 10, true) == 2, "escalate after hold");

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
        }

        private static void Expect(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("AdaptivePolicy.Check failed: " + name);
        }
    }
}
