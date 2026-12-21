using System;
using System.Collections.Generic;

namespace Admirroring;

// 순수 결정 로직(Native/UI 접근 없음). Host가 표본을 만들어 Evaluate에 넘기고, 명령이 확인(Ack)/실패(Fail)되면 알려 준다.
internal struct LatencyInput {
    public long Now;
    public bool Fresh;        // 새 프레임이 최근에 도착했고 패킷 나이가 정상(오래된 값은 무시)
    public bool Quiet;        // 키 누름/편집 없음. 복구(화질 올리기)에만 필요하다. 긴급 대응은 항상 허용.
    public bool AllowVideo;   // 크기/FPS 변경 허용(키 편집 중이면 false)
    public int Delay, Mean, P95, Max;      // 현재/30초 평균/P95/최대 상대 지연(ms)
    public int D70, D120, D250;            // 지연 >=70/120/250ms 연속 지속 시간(ms)
    public int QueueDepth, QueueAge;       // 압축 큐 개수 / 가장 오래 기다린 ms
    public int Link, Phone;                // 전송/폰 지연(ms)
    public int Tier, WifiTier, Heat;       // AdaptivePolicy 단계(열/GPU), WifiPolicy 단계, 열 심각도(-1=알 수 없음)
    public double Gpu;                     // GPU 사용률(%), -1=알 수 없음
}
internal struct LatencyDecision {
    public bool Change, Force, Video;      // Video: 크기/FPS 변경 또는 강제 재설정(BeginVideoTransition 필요)
    public int Size, Fps, Mbps;
    public string Reason;
}
internal sealed class LatencyPolicy {
    const int MinGapMs=300, EmergencyMs=400, SustainedMs=1200, QueueAgeHot=150, QueueDepthHot=8;
    const int ForceMs=250, ForceGapMs=12000, BaseRecoverMs=20000, MaxRecoverMs=90000, RecoverBackMs=40000;
    static readonly int[] SizeRungs={2240,1920,1680,1280}, FpsRungs={60,40,30}, MbpsRungs={16,12,8,6,4};
    readonly int cSize,cFps,cMbps;          // 사용자 상한(0 = 제한 없음)
    readonly int[] fpsL,mbpsL;
    int[] sizeL;
    int baseLong;
    readonly int[] lv=new int[3],trial=new int[3];   // 지연 기반 단계: 0=Mbps, 1=크기, 2=FPS
    int aSize,aFps,aMbps,pSize,pFps,pMbps;           // 적용 확인된 값 / 전송한 값
    bool pending,pRec,restoreNow;
    long ackAt=long.MinValue/4,backoffUntil,holdUntil,goodSince=-1,lastRecover=long.MinValue/4,lastForce=long.MinValue/4,lastFreshAt;
    int recoverMs=BaseRecoverMs,fails;
    public LatencyPolicy(int size,int fps,int mbps){
        cSize=Math.Max(0,size);cFps=Math.Max(0,fps);cMbps=Math.Max(0,mbps);
        fpsL=Ladder(cFps,FpsRungs);mbpsL=Ladder(cMbps,MbpsRungs);sizeL=new[]{cSize};
        aSize=cSize;aFps=cFps;aMbps=cMbps;
    }
    static int[] Ladder(int ceil,int[] rungs){
        var l=new List<int>{ceil};
        foreach(int r in rungs)if(ceil==0||r<ceil)l.Add(r);
        return l.ToArray();
    }
    public int Size=>aSize;
    public int Fps=>aFps;
    public int Mbps=>aMbps;
    public bool Pending=>pending;
    public int Fails=>fails;
    public int[] SizeLevels=>sizeL;
    public int[] FpsLevels=>fpsL;
    public int[] MbpsLevels=>mbpsL;
    public bool Reduced=>aSize!=cSize||aFps!=cFps||aMbps!=cMbps;
    public long RecoverRemainingMs(long now)=>goodSince<0?-1:Math.Max(0,recoverMs-(now-goodSince));
    int Eff()=>cSize>0?(baseLong>0?Math.Min(cSize,baseLong):cSize):baseLong;
    // 크기 요청이 만들 최종 긴 변. 기준 크기보다 키우지 않는다(회전해도 긴 변은 같다).
    public int ExpectedLongest(int size)=>size<=0?baseLong:Math.Min(baseLong>0?baseLong:size,size);
    // 기준(처음 확인된 긴 변)을 정한다. 이미 크기를 낮춘 뒤에는 단계 목록이 흔들리지 않도록 바꾸지 않는다.
    public void SetBaseline(int longest){
        if(longest<=0||pending||lv[1]>0&&baseLong>0)return;
        baseLong=longest;
        var l=new List<int>{cSize};
        int eff=Eff();
        foreach(int r in SizeRungs)if(r<eff-16)l.Add(r);
        sizeL=l.ToArray();
    }
    static int CapSize(int v,int cap,int eff){
        if(cap<=0)return v;
        if(eff>0&&eff<=cap+16)return v;
        return v==0||v>cap?cap:v;
    }
    static int Cap(int v,int cap)=>cap<=0?v:v==0||v>cap?cap:v;
    static bool Higher(int n,int o)=>n!=o&&(n==0||o!=0&&n>o);
    (int Size,int Fps,int Mbps) Compose(int[] l,int tier,int wt){
        int size=sizeL[Math.Min(l[1],sizeL.Length-1)],fps=fpsL[Math.Min(l[2],fpsL.Length-1)],mbps=mbpsL[Math.Min(l[0],mbpsL.Length-1)];
        int eff=Eff();
        int cap=tier==1?1920:tier==2?1680:tier>=3?1280:0;
        size=CapSize(size,cap,eff);
        if(tier>=3)fps=Cap(fps,30);
        if(wt>0){   // 기존 WifiPolicy 단계도 같은 결정에 합친다
            int ws=WifiPolicy.Size(int.MaxValue,wt),wf=WifiPolicy.Fps(int.MaxValue,wt);
            if(ws!=int.MaxValue)size=CapSize(size,ws,eff);
            if(wf!=int.MaxValue)fps=Cap(fps,wf);
            mbps=Cap(mbps,4);
        }
        return (size,fps,mbps);
    }
    // 같은 종류의 단계를 한 칸 옮긴다. 합성 결과가 달라지지 않으면(다른 상한이 가려 주면) 더 옮긴다.
    bool Move(int k,int dir,(int Size,int Fps,int Mbps) cur,in LatencyInput s){
        int max=(k==0?mbpsL.Length:k==1?sizeL.Length:fpsL.Length)-1;
        int o=trial[k];
        for(int n=o+dir;n>=0&&n<=max;n+=dir){
            trial[k]=n;
            if(Compose(trial,s.Tier,s.WifiTier)!=cur)return true;
        }
        trial[k]=o;return false;
    }
    public LatencyDecision Evaluate(in LatencyInput s){
        if(pending)return default;
        long now=s.Now;
        Array.Copy(lv,trial,3);
        var cur=Compose(lv,s.Tier,s.WifiTier);
        if(s.Fresh)lastFreshAt=now;
        // 마지막 적용 확인 이후로 관측된 시간만 인정한다: 변경 전의 오래된 지속 시간이 연속 단계 상승을 만들지 않는다.
        long since=Math.Max(0,now-ackAt);
        int d70=(int)Math.Min(Math.Max(0,s.D70),since),d120=(int)Math.Min(Math.Max(0,s.D120),since),d250=(int)Math.Min(Math.Max(0,s.D250),since);
        bool qHot=s.QueueAge>=QueueAgeHot||s.QueueDepth>=QueueDepthHot;
        bool emergency=s.Fresh&&(d120>=EmergencyMs||d250>=ForceMs||qHot&&d70>=300);
        bool moderate=s.Fresh&&(d70>=SustainedMs||s.P95>=100&&s.Mean>=60&&d70>=500);
        if(now<holdUntil&&!emergency)moderate=false;   // 수동 복원 직후에는 긴급이 아니면 바로 다시 낮추지 않는다
        bool blocked=now<backoffUntil||since<MinGapMs;
        string reason="";bool force=false;
        if(emergency||moderate){
            goodSince=-1;
            if(!blocked){
                bool dev=s.Tier>0||s.Heat>=2||s.Phone>=60&&s.Phone>=s.Link||s.Gpu>=85;
                bool linkFirst=!dev||s.Link>=60&&s.Link>s.Phone;
                // 링크 지연: 비트레이트 → 크기 → FPS. 폰/GPU/열: 크기 → FPS → 비트레이트.
                int[] order=linkFirst?new[]{0,1,2}:new[]{1,2,0};
                bool moved=false;
                foreach(int k in order){
                    if(k!=0&&!s.AllowVideo)continue;
                    if(Move(k,1,cur,s)){moved=true;break;}
                }
                if(moved){
                    reason=linkFirst?"링크 지연":"기기 지연";
                    if(now-lastRecover<RecoverBackMs)recoverMs=Math.Min(recoverMs*2,MaxRecoverMs);   // 복구 직후 재악화면 더 천천히 복구
                }else if(emergency&&d250>=ForceMs&&s.AllowVideo&&now-lastForce>=ForceGapMs){
                    force=true;reason="강제 재설정";lastForce=now;   // 마지막 수단. 더 줄일 단계가 없고 지연이 계속될 때만.
                }
            }
        }else{
            bool calm=s.Fresh&&s.Tier==0&&s.WifiTier==0&&s.Heat<=1&&s.D70==0&&s.Delay<45&&s.P95<50&&s.Max<110&&s.QueueAge<60&&!(s.Gpu>=80);
            if(s.Fresh&&!calm)goodSince=-1;
            else if(!s.Fresh&&now-lastFreshAt>5000)goodSince=-1;
            else if(calm&&goodSince<0)goodSince=now;
            if(calm&&goodSince>=0&&s.Quiet&&now-goodSince>=recoverMs&&!blocked){
                foreach(int k in new[]{2,1,0}){   // 복구: FPS → 크기 → 비트레이트, 한 번에 한 단계
                    if(k!=0&&!s.AllowVideo)continue;
                    if(Move(k,-1,cur,s)){reason="복구";break;}
                }
                if(reason!="")goodSince=now;
            }
        }
        var t=Compose(trial,s.Tier,s.WifiTier);
        if(!s.AllowVideo){t.Size=aSize;t.Fps=aFps;}
        if(restoreNow&&reason=="")reason="수동 복원";
        if(t.Size==aSize&&t.Fps==aFps&&t.Mbps==aMbps&&!force)return default;
        if(reason==""){   // 열/GPU/Wi-Fi 단계 변화로 인한 변경
            reason=s.Tier>0?"발열/GPU 완화":s.WifiTier>0?"Wi-Fi 완화":"복구";
            if(!(s.Tier>=3)&&blocked)return default;
            bool down=Higher(aSize,t.Size)||Higher(aFps,t.Fps)||Higher(aMbps,t.Mbps);
            bool up=Higher(t.Size,aSize)||Higher(t.Fps,aFps)||Higher(t.Mbps,aMbps);
            if(up&&!down&&!s.Quiet)return default;   // 화질 올리기는 입력 중이 아닐 때만
        }
        pending=true;pSize=t.Size;pFps=t.Fps;pMbps=t.Mbps;pRec=reason=="복구";
        return new LatencyDecision{Change=true,Force=force,Video=force||t.Size!=aSize||t.Fps!=aFps,Size=t.Size,Fps=t.Fps,Mbps=t.Mbps,Reason=reason};
    }
    // 마지막으로 보낸 명령이 확인(필요하면 영상 크기까지)됐다.
    public void Ack(long now){
        if(!pending)return;
        pending=false;aSize=pSize;aFps=pFps;aMbps=pMbps;Array.Copy(trial,lv,3);
        ackAt=now;fails=0;restoreNow=false;
        if(pRec)lastRecover=now;
        if(lv[0]==0&&lv[1]==0&&lv[2]==0)recoverMs=BaseRecoverMs;
    }
    // 거부/시간 초과/전송 실패. 상태는 마지막 확인값을 유지하고 지수적으로 쉰다(5·10·20·40·60초).
    public void Fail(long now){
        pending=false;fails++;ackAt=now;restoreNow=false;
        backoffUntil=now+Math.Min(5000L<<Math.Min(fails-1,4),60000);
        Array.Copy(lv,trial,3);
    }
    // 수동 복원: 지연 단계를 모두 0으로 두고 한동안 긴급이 아닌 하향을 막는다.
    public void Restore(long now){
        Array.Clear(lv);Array.Clear(trial);
        pending=false;restoreNow=true;holdUntil=now+20000;backoffUntil=0;goodSince=-1;recoverMs=BaseRecoverMs;
    }
}
