// video.cpp - FFmpeg D3D11VA 저지연 비디오 브리지 (video.dll)
//
// 빌드: llvm-mingw clang++ -std=c++17 -shared video.cpp -o video.dll
//       -lavcodec -lavutil -lswscale -ld3d11 -ldxgi -lgdi32 -luser32 -lole32 -luuid -static-libstdc++
//
// 경로 1 (mode 1, D3D11VA): avcodec H.264 -> AV_PIX_FMT_D3D11 텍스처 배열 슬라이스
//        -> 동일 디바이스 ID3D11VideoContext::VideoProcessorBlt -> DXGI flip 스왑체인(BGRA)
// 경로 2 (mode 2, CPU)   : avcodec H.264 -> swscale BGRA -> GDI StretchDIBits
//
// 모든 함수는 동일한 네이티브 스레드에서 호출된다고 가정한다 (내부 동기화 없음).

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <d3d11_4.h>
#include <dxgi1_3.h>

#include <algorithm>
#include <cerrno>
#include <cstdint>
#include <cstring>
#include <memory>
#include <new>
#include <utility>
#include <vector>

// system 헤더를 먼저 포함해 두었으므로 extern "C" 안에서 재포함되지 않는다.
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/buffer.h>
#include <libavutil/frame.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/pixfmt.h>
#include <libswscale/swscale.h>
}

namespace {

// ---- 반환 코드 ------------------------------------------------------------
constexpr int kErrArg = -1;     // 잘못된 인자
constexpr int kErrDecode = -2;  // 디코드 실패
constexpr int kErrRender = -3;  // 렌더/표시 실패
constexpr int kErrOpen = -4;    // 디코더 (재)초기화 실패
constexpr int kErrState = -5;   // 내부 예외
constexpr int kHwFail = -1000;  // 내부 전용: GPU 경로 실패 -> CPU 폴백 필요

constexpr int kGateMissLimit = 120;  // 프레임 지연 게이트가 연속으로 막힐 때 강제 통과 기준

// ---- 최소 COM 스마트 포인터 (ATL/WRL 미사용) -------------------------------
template <class T>
class ComPtr {
public:
    ComPtr() = default;
    ~ComPtr() { reset(); }
    ComPtr(const ComPtr& o) : p_(o.p_) { if (p_) p_->AddRef(); }
    ComPtr(ComPtr&& o) noexcept : p_(o.p_) { o.p_ = nullptr; }
    ComPtr& operator=(ComPtr o) noexcept { std::swap(p_, o.p_); return *this; }

    T* Get() const { return p_; }
    T* operator->() const { return p_; }
    explicit operator bool() const { return p_ != nullptr; }

    void reset() { if (p_) { p_->Release(); p_ = nullptr; } }
    // 기존 참조를 해제하고 AddRef 한 새 포인터를 보관한다.
    void assign(T* p) { if (p) p->AddRef(); reset(); p_ = p; }
    T** ReleaseAndGetAddressOf() { reset(); return &p_; }

    template <class U>
    HRESULT As(ComPtr<U>& out) const {
        if (!p_) return E_POINTER;
        return p_->QueryInterface(__uuidof(U), reinterpret_cast<void**>(out.ReleaseAndGetAddressOf()));
    }

private:
    T* p_ = nullptr;
};

// ---- FFmpeg / Win32 RAII --------------------------------------------------
struct CodecCtxDel { void operator()(AVCodecContext* c) const { avcodec_free_context(&c); } };
struct FrameDel    { void operator()(AVFrame* f) const { av_frame_free(&f); } };
struct PacketDel   { void operator()(AVPacket* p) const { av_packet_free(&p); } };
struct BufferDel   { void operator()(AVBufferRef* b) const { av_buffer_unref(&b); } };
struct SwsDel      { void operator()(SwsContext* s) const { sws_freeContext(s); } };
struct HandleDel   { void operator()(HANDLE h) const { if (h) CloseHandle(h); } };

using CodecCtxPtr = std::unique_ptr<AVCodecContext, CodecCtxDel>;
using FramePtr = std::unique_ptr<AVFrame, FrameDel>;
using PacketPtr = std::unique_ptr<AVPacket, PacketDel>;
using BufferPtr = std::unique_ptr<AVBufferRef, BufferDel>;
using SwsPtr = std::unique_ptr<SwsContext, SwsDel>;
using HandlePtr = std::unique_ptr<void, HandleDel>;

struct DcLease {
    HWND wnd;
    HDC dc;
    explicit DcLease(HWND w) : wnd(w), dc(GetDC(w)) {}
    ~DcLease() { if (dc) ReleaseDC(wnd, dc); }
    DcLease(const DcLease&) = delete;
    DcLease& operator=(const DcLease&) = delete;
};

// ---- 기하/색 유틸 ---------------------------------------------------------
struct Fit { int x, y, w, h; };

// 표시 크기(dw x dh)를 클라이언트(cw x ch) 안에 비율 유지로 중앙 배치한다.
Fit fitRect(int cw, int ch, int dw, int dh) {
    Fit r{0, 0, cw, ch};
    if (cw <= 0 || ch <= 0 || dw <= 0 || dh <= 0) return r;
    if (static_cast<int64_t>(cw) * dh > static_cast<int64_t>(ch) * dw) {
        r.h = ch;
        r.w = static_cast<int>((static_cast<int64_t>(ch) * dw + dh / 2) / dh);
    } else {
        r.w = cw;
        r.h = static_cast<int>((static_cast<int64_t>(cw) * dh + dw / 2) / dw);
    }
    r.w = std::min(std::max(r.w, 1), cw);
    r.h = std::min(std::max(r.h, 1), ch);
    r.x = (cw - r.w) / 2;
    r.y = (ch - r.h) / 2;
    return r;
}

// SAR 을 반영한 표시 크기
void displaySize(const AVFrame* f, int& dw, int& dh) {
    dw = f->width;
    dh = f->height;
    const AVRational s = f->sample_aspect_ratio;
    if (s.num > 0 && s.den > 0 && s.num != s.den) {
        dw = static_cast<int>((static_cast<int64_t>(f->width) * s.num + s.den / 2) / s.den);
        dw = std::max(dw, 1);
    }
}

struct ColorInfo { bool bt709; bool full; };

// 스트림 메타데이터가 없으면 해상도 기반 휴리스틱(HD 이상 = BT.709)
ColorInfo colorOf(const AVFrame* f) {
    ColorInfo c{};
    c.full = (f->color_range == AVCOL_RANGE_JPEG);
    switch (f->colorspace) {
        case AVCOL_SPC_BT709: c.bt709 = true; break;
        case AVCOL_SPC_BT470BG:
        case AVCOL_SPC_SMPTE170M: c.bt709 = false; break;
        default: c.bt709 = f->height >= 720; break;
    }
    return c;
}

AVPixelFormat getFormatD3D11(AVCodecContext*, const AVPixelFormat* fmts) {
    for (const AVPixelFormat* p = fmts; *p != AV_PIX_FMT_NONE; ++p) {
        if (*p == AV_PIX_FMT_D3D11) return *p;
    }
    return AV_PIX_FMT_NONE;  // 하드웨어 불가 -> 디코드 오류 -> CPU 폴백
}

// ---- 본체 -----------------------------------------------------------------
class Video {
public:
    explicit Video(HWND hwnd) : hwnd_(hwnd) {}
    ~Video() { shutdown(); }
    Video(const Video&) = delete;
    Video& operator=(const Video&) = delete;

    bool open(bool software);
    int push(const uint8_t* d, int n, int64_t pts, int present, int* ow, int* oh);
    int mode() const { return mode_; }

private:
    struct BackBuf {
        ComPtr<ID3D11Texture2D> tex;
        ComPtr<ID3D11VideoProcessorOutputView> vpov;
        ComPtr<ID3D11RenderTargetView> rtv;
    };
    struct SwsKey {
        int sw = 0, sh = 0, fmt = -1, dw = 0, dh = 0, cs = -1;
        bool full = false;
        bool operator==(const SwsKey& o) const {
            return sw == o.sw && sh == o.sh && fmt == o.fmt && dw == o.dw && dh == o.dh &&
                   cs == o.cs && full == o.full;
        }
    };

    // 수명 관리
    void shutdown();
    bool openDecoder(bool hw);
    void closeDecoder();
    bool fallbackToSoftware();

    // 디코드
    int decode(const uint8_t* d, int n, int64_t pts);
    int receiveAll();
    int replay(const uint8_t* d, int n, int64_t pts, bool curIdr);
    void buildKeyPacket(std::vector<uint8_t>& out) const;
    void scan(const uint8_t* d, int n, bool& sps, bool& idr);
    bool deviceLost() const;

    // D3D11
    bool initD3D();
    bool createSwapChain();
    bool checkVpSupport();
    bool initHwDevice();
    void teardownD3D();
    bool resizeSwapChain(UINT w, UINT h);
    bool ensureVp(const D3D11_TEXTURE2D_DESC& td, int outW, int outH);
    void resetVp();
    ID3D11VideoProcessorInputView* inputView(ID3D11Texture2D* tex, UINT slice, const D3D11_TEXTURE2D_DESC& td);
    BackBuf* backBuffer();
    void applyVpState(const AVFrame* f, int cw, int ch, const Fit& fit);
    int presentHw();

    // CPU
    int presentSw();

    HWND hwnd_;
    int mode_ = 0;

    // FFmpeg
    CodecCtxPtr dec_;
    PacketPtr pkt_;
    FramePtr frame_;
    FramePtr tmp_;
    BufferPtr hwDev_;
    SwsPtr sws_;
    SwsKey swsKey_;
    bool hwOk_ = false;  // 하드웨어 프레임을 한 번이라도 정상 수신했는가

    // 폴백 재생용 캐시
    std::vector<uint8_t> params_;     // 마지막 SPS/PPS (Annex B)
    std::vector<uint8_t> paramsTmp_;
    std::vector<uint8_t> keyAu_;      // 마지막 IDR 액세스 유닛
    std::vector<uint8_t> replayBuf_;
    bool keyHasSps_ = false;

    // D3D11
    ComPtr<ID3D11Device> dev_;
    ComPtr<ID3D11DeviceContext> ictx_;
    ComPtr<ID3D11VideoDevice> vdev_;
    ComPtr<ID3D11VideoContext> vctx_;
    ComPtr<IDXGIFactory2> factory_;
    ComPtr<IDXGISwapChain1> sc_;
    HandlePtr waitable_;
    UINT scFlags_ = 0;
    UINT scW_ = 0, scH_ = 0;
    int gateMiss_ = 0;

    ComPtr<ID3D11VideoProcessorEnumerator> vpEnum_;
    ComPtr<ID3D11VideoProcessor> vp_;
    UINT vpInW_ = 0, vpInH_ = 0;
    int vpOutW_ = 0, vpOutH_ = 0;
    int csKey_ = -1;
    RECT srcRect_{}, dstRect_{}, outRect_{};
    ComPtr<ID3D11Texture2D> inTex_;
    std::vector<ComPtr<ID3D11VideoProcessorInputView>> inViews_;
    std::vector<BackBuf> backBufs_;

    // CPU 출력
    std::vector<uint8_t> dib_;
};

// ---------------------------------------------------------------------------
// 수명 관리
// ---------------------------------------------------------------------------
bool Video::open(bool software) {
    pkt_.reset(av_packet_alloc());
    frame_.reset(av_frame_alloc());
    tmp_.reset(av_frame_alloc());
    if (!pkt_ || !frame_ || !tmp_) return false;

    if (!software) {
        if (initD3D() && initHwDevice() && openDecoder(true)) {
            mode_ = 1;
            return true;
        }
        // 하드웨어 경로 실패: 스왑체인이 HWND 를 점유하지 않도록 모두 정리하고 CPU 로 전환
        closeDecoder();
        hwDev_.reset();
        teardownD3D();
    }
    if (!openDecoder(false)) return false;
    mode_ = 2;
    return true;
}

void Video::shutdown() {
    sws_.reset();
    closeDecoder();
    hwDev_.reset();
    teardownD3D();
}

bool Video::openDecoder(bool hw) {
    closeDecoder();
    hwOk_ = false;

    const AVCodec* codec = avcodec_find_decoder(AV_CODEC_ID_H264);
    if (!codec) return false;
    CodecCtxPtr c(avcodec_alloc_context3(codec));
    if (!c) return false;

    c->thread_count = 1;  // 단일 스레드: 프레임 스레딩 지연 없음
    c->flags |= AV_CODEC_FLAG_LOW_DELAY;
    c->flags2 |= AV_CODEC_FLAG2_FAST;
    if (hw) {
        if (!hwDev_) return false;
        c->hw_device_ctx = av_buffer_ref(hwDev_.get());
        if (!c->hw_device_ctx) return false;
        c->get_format = getFormatD3D11;
    }
    if (avcodec_open2(c.get(), codec, nullptr) < 0) return false;
    dec_ = std::move(c);
    return true;
}

void Video::closeDecoder() {
    if (frame_) av_frame_unref(frame_.get());
    if (tmp_) av_frame_unref(tmp_.get());
    if (pkt_) av_packet_unref(pkt_.get());
    dec_.reset();  // hw_device_ctx / hw_frames_ctx 참조도 함께 해제
}

bool Video::fallbackToSoftware() {
    closeDecoder();
    hwDev_.reset();
    teardownD3D();
    mode_ = 2;
    return openDecoder(false);
}

bool Video::deviceLost() const {
    return dev_ && dev_->GetDeviceRemovedReason() != S_OK;
}

// ---------------------------------------------------------------------------
// Annex B 스캔 / 폴백 재생용 캐시
// ---------------------------------------------------------------------------
void Video::scan(const uint8_t* d, int n, bool& sps, bool& idr) {
    paramsTmp_.clear();
    int paramStart = -1;
    auto flush = [&](int end) {
        if (paramStart >= 0) {
            paramsTmp_.insert(paramsTmp_.end(), d + paramStart, d + end);
            paramStart = -1;
        }
    };
    for (int i = 0; i + 3 < n;) {
        if (d[i + 2] > 1) { i += 3; continue; }  // 이 구간에는 시작 코드가 있을 수 없음
        if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) {
            flush(i);
            const int t = d[i + 3] & 0x1f;
            if (t == 7) { sps = true; paramStart = i; }
            else if (t == 8) { paramStart = i; }
            else if (t == 5) { idr = true; }
            i += 3;
        } else {
            ++i;
        }
    }
    flush(n);
}

void Video::buildKeyPacket(std::vector<uint8_t>& out) const {
    out.clear();
    if (!keyHasSps_) out = params_;
    out.insert(out.end(), keyAu_.begin(), keyAu_.end());
}

// ---------------------------------------------------------------------------
// 디코드
// ---------------------------------------------------------------------------
int Video::receiveAll() {
    int got = 0;
    for (;;) {
        const int r = avcodec_receive_frame(dec_.get(), tmp_.get());
        if (r == AVERROR(EAGAIN) || r == AVERROR_EOF) break;
        if (r < 0) return got ? got : r;
        av_frame_unref(frame_.get());  // 가장 최신 프레임만 유지
        av_frame_move_ref(frame_.get(), tmp_.get());
        got = 1;
    }
    return got;
}

// 반환: 1 = frame_ 에 프레임 있음, 0 = 출력 없음, <0 = FFmpeg 오류
int Video::decode(const uint8_t* d, int n, int64_t pts) {
    if (!dec_) return AVERROR(EINVAL);
    av_packet_unref(pkt_.get());
    if (av_new_packet(pkt_.get(), n) < 0) return AVERROR(ENOMEM);
    std::memcpy(pkt_->data, d, static_cast<size_t>(n));
    pkt_->pts = pts;
    pkt_->dts = pts;

    int got = 0;
    int r = avcodec_send_packet(dec_.get(), pkt_.get());
    if (r == AVERROR(EAGAIN)) {
        got = receiveAll();
        if (got < 0) { av_packet_unref(pkt_.get()); return got; }
        r = avcodec_send_packet(dec_.get(), pkt_.get());
    }
    av_packet_unref(pkt_.get());
    if (r < 0) return r;

    const int g2 = receiveAll();
    if (g2 < 0) return got;
    return got | g2;
}

// 폴백 직후 새 소프트웨어 디코더를 IDR 부터 다시 채운다. 오류는 0(출력 없음)으로 취급한다.
int Video::replay(const uint8_t* d, int n, int64_t pts, bool curIdr) {
    if (curIdr) {
        buildKeyPacket(replayBuf_);  // keyAu_ 는 현재 패킷으로 이미 갱신되어 있음
        const int g = decode(replayBuf_.data(), static_cast<int>(replayBuf_.size()), pts);
        return g < 0 ? 0 : g;
    }
    if (!keyAu_.empty()) {
        buildKeyPacket(replayBuf_);
        decode(replayBuf_.data(), static_cast<int>(replayBuf_.size()), pts);
        av_frame_unref(frame_.get());
    }
    const int g = decode(d, n, pts);
    return g < 0 ? 0 : g;
}

int Video::push(const uint8_t* d, int n, int64_t pts, int present, int* ow, int* oh) {
    if (n==0 && frame_ && frame_->data[0]) {
        return mode_==1 ? presentHw() : presentSw();
    }
    if (!d || n <= 0 || !dec_) return kErrArg;

    bool sps = false, idr = false;
    scan(d, n, sps, idr);
    if (sps) params_.swap(paramsTmp_);
    if (idr) {
        keyAu_.assign(d, d + n);
        keyHasSps_ = sps;
    }

    int got = decode(d, n, pts);
    if (mode_ == 1) {
        // 키 프레임인데 하드웨어가 한 번도 성공하지 못했거나, 디바이스 소실, 또는 소프트웨어 포맷 수신
        const bool hwFail = (got < 0 && ((sps && idr && !hwOk_) || deviceLost())) ||
                            (got > 0 && frame_->format != AV_PIX_FMT_D3D11);
        if (hwFail) {
            if (!fallbackToSoftware()) return kErrOpen;
            got = replay(d, n, pts, idr);
        } else if (got > 0) {
            hwOk_ = true;
        }
    }
    if (got < 0) return kErrDecode;
    if (got == 0) return 0;

    if (ow) *ow = frame_->width;
    if (oh) *oh = frame_->height;

    int r = 0;
    if (present) {
        r = (mode_ == 1) ? presentHw() : presentSw();
        if (r == kHwFail) {
            if (!fallbackToSoftware()) {
                av_frame_unref(frame_.get());
                return kErrOpen;
            }
            got = replay(d, n, pts, idr);
            if (got > 0) {
                if (ow) *ow = frame_->width;
                if (oh) *oh = frame_->height;
                r = presentSw();
            } else {
                r = 0;
            }
        }
    }
    // 정지 화면에서도 창 크기를 바꾸면 다시 그릴 수 있게 마지막 프레임 하나를 유지한다.
    return r;
}

// ---------------------------------------------------------------------------
// D3D11 초기화/정리
// ---------------------------------------------------------------------------
bool Video::initD3D() {
    const UINT flags = D3D11_CREATE_DEVICE_VIDEO_SUPPORT | D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0,
                                        D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0};
    D3D_FEATURE_LEVEL got{};
    HRESULT hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, levels, 4,
                                   D3D11_SDK_VERSION, dev_.ReleaseAndGetAddressOf(), &got,
                                   ictx_.ReleaseAndGetAddressOf());
    if (hr == E_INVALIDARG) {  // 11.1 을 모르는 런타임
        hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, levels + 1, 3,
                               D3D11_SDK_VERSION, dev_.ReleaseAndGetAddressOf(), &got,
                               ictx_.ReleaseAndGetAddressOf());
    }
    if (FAILED(hr)) return false;

    ComPtr<ID3D11Multithread> mt;
    if (SUCCEEDED(ictx_.As(mt))) mt->SetMultithreadProtected(TRUE);

    if (FAILED(dev_.As(vdev_)) || FAILED(ictx_.As(vctx_))) return false;
    if (!checkVpSupport()) return false;
    return createSwapChain();
}

bool Video::checkVpSupport() {
    D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
    cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    cd.InputFrameRate = {60, 1};
    cd.InputWidth = cd.OutputWidth = 1280;
    cd.InputHeight = cd.OutputHeight = 720;
    cd.OutputFrameRate = {60, 1};
    cd.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;

    ComPtr<ID3D11VideoProcessorEnumerator> e;
    if (FAILED(vdev_->CreateVideoProcessorEnumerator(&cd, e.ReleaseAndGetAddressOf()))) return false;
    UINT in = 0, out = 0;
    if (FAILED(e->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &in)) ||
        !(in & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_INPUT)) return false;
    if (FAILED(e->CheckVideoProcessorFormat(DXGI_FORMAT_B8G8R8A8_UNORM, &out)) ||
        !(out & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT)) return false;
    return true;
}

bool Video::createSwapChain() {
    RECT rc{};
    GetClientRect(hwnd_, &rc);
    const UINT w = static_cast<UINT>(std::max<LONG>(1, rc.right - rc.left));
    const UINT h = static_cast<UINT>(std::max<LONG>(1, rc.bottom - rc.top));

    // 디코더/VP 와 동일한 어댑터의 팩토리를 사용
    ComPtr<IDXGIDevice1> dxgiDev;
    if (FAILED(dev_.As(dxgiDev))) return false;
    dxgiDev->SetMaximumFrameLatency(1);
    ComPtr<IDXGIAdapter> adapter;
    if (FAILED(dxgiDev->GetAdapter(adapter.ReleaseAndGetAddressOf()))) return false;
    if (FAILED(adapter->GetParent(__uuidof(IDXGIFactory2),
                                  reinterpret_cast<void**>(factory_.ReleaseAndGetAddressOf())))) return false;

    const DXGI_SWAP_EFFECT effects[] = {DXGI_SWAP_EFFECT_FLIP_DISCARD, DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL};
    for (DXGI_SWAP_EFFECT effect : effects) {
        for (int useWait = 1; useWait >= 0; --useWait) {
            DXGI_SWAP_CHAIN_DESC1 d{};
            d.Width = w;
            d.Height = h;
            d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            d.SampleDesc.Count = 1;
            d.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
            d.BufferCount = 2;
            d.Scaling = DXGI_SCALING_STRETCH;
            d.SwapEffect = effect;
            d.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
            d.Flags = useWait ? DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT : 0;

            if (FAILED(factory_->CreateSwapChainForHwnd(dev_.Get(), hwnd_, &d, nullptr, nullptr,
                                                        sc_.ReleaseAndGetAddressOf()))) continue;
            scFlags_ = d.Flags;
            scW_ = w;
            scH_ = h;
            if (useWait) {
                ComPtr<IDXGISwapChain2> sc2;
                if (SUCCEEDED(sc_.As(sc2)) && SUCCEEDED(sc2->SetMaximumFrameLatency(1))) {
                    waitable_.reset(sc2->GetFrameLatencyWaitableObject());
                }
            }
            // Alt+Enter / 창 상태 변경을 DXGI 가 가로채지 않도록 한다 (호스트 앱이 창을 관리)
            factory_->MakeWindowAssociation(hwnd_, DXGI_MWA_NO_ALT_ENTER | DXGI_MWA_NO_WINDOW_CHANGES);
            return true;
        }
    }
    return false;
}

bool Video::initHwDevice() {
    BufferPtr ref(av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA));
    if (!ref) return false;
    auto* hd = reinterpret_cast<AVHWDeviceContext*>(ref->data);
    auto* dc = static_cast<AVD3D11VADeviceContext*>(hd->hwctx);
    dev_->AddRef();  // FFmpeg 가 해제 시 Release 한다
    dc->device = dev_.Get();
    if (av_hwdevice_ctx_init(ref.get()) < 0) return false;
    hwDev_ = std::move(ref);
    return true;
}

void Video::teardownD3D() {
    inViews_.clear();
    inTex_.reset();
    backBufs_.clear();
    vp_.reset();
    vpEnum_.reset();
    if (ictx_) {
        ictx_->ClearState();
        ictx_->Flush();
    }
    waitable_.reset();
    sc_.reset();
    factory_.reset();
    vctx_.reset();
    vdev_.reset();
    ictx_.reset();
    dev_.reset();
    scW_ = scH_ = 0;
    vpInW_ = vpInH_ = 0;
    vpOutW_ = vpOutH_ = 0;
    csKey_ = -1;
    gateMiss_ = 0;
}

bool Video::resizeSwapChain(UINT w, UINT h) {
    // 백버퍼를 참조하는 모든 객체를 먼저 해제해야 ResizeBuffers 가 성공한다
    resetVp();
    ictx_->ClearState();
    ictx_->Flush();
    if (FAILED(sc_->ResizeBuffers(0, w, h, DXGI_FORMAT_UNKNOWN, scFlags_))) return false;
    scW_ = w;
    scH_ = h;
    return true;
}

void Video::resetVp() {
    backBufs_.clear();
    inViews_.clear();
    inTex_.reset();
    vp_.reset();
    vpEnum_.reset();
    vpInW_ = vpInH_ = 0;
    vpOutW_ = vpOutH_ = 0;
    csKey_ = -1;
    srcRect_ = dstRect_ = outRect_ = RECT{};
}

bool Video::ensureVp(const D3D11_TEXTURE2D_DESC& td, int outW, int outH) {
    if (vp_ && vpInW_ == td.Width && vpInH_ == td.Height && vpOutW_ == outW && vpOutH_ == outH) return true;
    resetVp();

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
    cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    cd.InputFrameRate = {60, 1};
    cd.InputWidth = td.Width;
    cd.InputHeight = td.Height;
    cd.OutputFrameRate = {60, 1};
    cd.OutputWidth = static_cast<UINT>(outW);
    cd.OutputHeight = static_cast<UINT>(outH);
    cd.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
    if (FAILED(vdev_->CreateVideoProcessorEnumerator(&cd, vpEnum_.ReleaseAndGetAddressOf()))) return false;
    if (FAILED(vdev_->CreateVideoProcessor(vpEnum_.Get(), 0, vp_.ReleaseAndGetAddressOf()))) return false;

    vctx_->VideoProcessorSetStreamFrameFormat(vp_.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    vctx_->VideoProcessorSetStreamAutoProcessingMode(vp_.Get(), 0, FALSE);  // 노이즈 제거 등 자동 처리 끄기

    D3D11_VIDEO_COLOR black{};
    black.RGBA.A = 1.0f;
    vctx_->VideoProcessorSetOutputBackgroundColor(vp_.Get(), FALSE, &black);

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE outCs{};  // RGB 풀레인지 출력
    outCs.Usage = 0;
    outCs.RGB_Range = 0;
    vctx_->VideoProcessorSetOutputColorSpace(vp_.Get(), &outCs);

    vpInW_ = td.Width;
    vpInH_ = td.Height;
    vpOutW_ = outW;
    vpOutH_ = outH;
    return true;
}

ID3D11VideoProcessorInputView* Video::inputView(ID3D11Texture2D* tex, UINT slice,
                                                const D3D11_TEXTURE2D_DESC& td) {
    if (inTex_.Get() != tex) {  // 디코더 재초기화(해상도 변경 등)로 텍스처가 바뀜
        inViews_.clear();
        inTex_.assign(tex);
        inViews_.resize(td.ArraySize);
    }
    if (slice >= inViews_.size()) return nullptr;
    if (!inViews_[slice]) {
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC iv{};
        iv.FourCC = 0;
        iv.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        iv.Texture2D.MipSlice = 0;
        iv.Texture2D.ArraySlice = slice;
        if (FAILED(vdev_->CreateVideoProcessorInputView(tex, vpEnum_.Get(), &iv,
                                                        inViews_[slice].ReleaseAndGetAddressOf()))) return nullptr;
    }
    return inViews_[slice].Get();
}

Video::BackBuf* Video::backBuffer() {
    ComPtr<ID3D11Texture2D> t;
    if (FAILED(sc_->GetBuffer(0, __uuidof(ID3D11Texture2D), reinterpret_cast<void**>(t.ReleaseAndGetAddressOf())))) {
        return nullptr;
    }
    for (auto& b : backBufs_) {
        if (b.tex.Get() == t.Get()) return &b;
    }
    if (backBufs_.size() >= 8) backBufs_.clear();

    BackBuf nb;
    nb.tex = t;
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC ov{};
    ov.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    ov.Texture2D.MipSlice = 0;
    if (FAILED(vdev_->CreateVideoProcessorOutputView(t.Get(), vpEnum_.Get(), &ov,
                                                     nb.vpov.ReleaseAndGetAddressOf()))) return nullptr;
    dev_->CreateRenderTargetView(t.Get(), nullptr, nb.rtv.ReleaseAndGetAddressOf());  // 실패해도 치명적이지 않음
    backBufs_.push_back(std::move(nb));
    return &backBufs_.back();
}

void Video::applyVpState(const AVFrame* f, int cw, int ch, const Fit& fit) {
    const ColorInfo ci = colorOf(f);
    const int key = (ci.bt709 ? 1 : 0) | (ci.full ? 2 : 0);
    if (key != csKey_) {
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE cs{};
        cs.Usage = 0;
        cs.RGB_Range = 0;
        cs.YCbCr_Matrix = ci.bt709 ? 1 : 0;
        cs.YCbCr_xvYCC = 0;
        cs.Nominal_Range = ci.full ? D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255
                                   : D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        vctx_->VideoProcessorSetStreamColorSpace(vp_.Get(), 0, &cs);
        csKey_ = key;
    }

    // 텍스처는 코딩 크기(예: 1088)일 수 있으므로 보이는 영역만 소스로 지정
    const RECT src{0, 0, f->width, f->height};
    const RECT dst{fit.x, fit.y, fit.x + fit.w, fit.y + fit.h};
    const RECT out{0, 0, cw, ch};
    if (std::memcmp(&src, &srcRect_, sizeof(RECT)) != 0) {
        vctx_->VideoProcessorSetStreamSourceRect(vp_.Get(), 0, TRUE, &src);
        srcRect_ = src;
    }
    if (std::memcmp(&dst, &dstRect_, sizeof(RECT)) != 0) {
        vctx_->VideoProcessorSetStreamDestRect(vp_.Get(), 0, TRUE, &dst);
        dstRect_ = dst;
    }
    if (std::memcmp(&out, &outRect_, sizeof(RECT)) != 0) {
        vctx_->VideoProcessorSetOutputTargetRect(vp_.Get(), TRUE, &out);  // dst 밖은 배경색(검정)으로 채워짐
        outRect_ = out;
    }
}

// 반환: 1 = 표시됨, 0 = 건너뜀(최소화/지연/가려짐), kHwFail = CPU 폴백 필요
int Video::presentHw() {
    AVFrame* f = frame_.get();
    auto* tex = reinterpret_cast<ID3D11Texture2D*>(f->data[0]);
    const UINT slice = static_cast<UINT>(reinterpret_cast<uintptr_t>(f->data[1]));
    if (f->format != AV_PIX_FMT_D3D11 || !tex || !sc_) return kHwFail;

    RECT rc{};
    if (!GetClientRect(hwnd_, &rc)) return kHwFail;
    const int cw = rc.right - rc.left;
    const int ch = rc.bottom - rc.top;
    if (cw <= 0 || ch <= 0) return 0;  // 최소화 등

    if (static_cast<UINT>(cw) != scW_ || static_cast<UINT>(ch) != scH_) {
        if (!resizeSwapChain(static_cast<UINT>(cw), static_cast<UINT>(ch))) return kHwFail;
    }

    D3D11_TEXTURE2D_DESC td{};
    tex->GetDesc(&td);
    if (!ensureVp(td, cw, ch)) return kHwFail;
    ID3D11VideoProcessorInputView* iv = inputView(tex, slice, td);
    if (!iv) return kHwFail;
    BackBuf* bb = backBuffer();
    if (!bb) return kHwFail;

    int dw = 0, dh = 0;
    displaySize(f, dw, dh);
    const Fit fit = fitRect(cw, ch, dw, dh);
    applyVpState(f, cw, ch, fit);

    // 비차단 게이트: 이전 프레임이 아직 표시 중이면 변환/Present 를 건너뛴다 (디코드는 이미 끝남).
    // 대기 객체는 Present 직전에만 소비해야 세마포어 카운트가 어긋나지 않는다.
    UINT presentFlags = DXGI_PRESENT_DO_NOT_WAIT;
    if (waitable_) {
        if (WaitForSingleObject(waitable_.get(), 0) == WAIT_OBJECT_0) {
            presentFlags = 0;  // 게이트 통과: 큐에 여유가 보장되므로 막히지 않음
            gateMiss_ = 0;
        } else if (++gateMiss_ < kGateMissLimit) {
            return 0;
        } else {
            gateMiss_ = 0;  // 오래 막히면(가려진 창 등) 대기 없이 한 번 시도
        }
    }

    const bool boxed = fit.w != cw || fit.h != ch;
    if (boxed && bb->rtv) {
        const FLOAT black[4] = {0.f, 0.f, 0.f, 1.f};
        ictx_->ClearRenderTargetView(bb->rtv.Get(), black);
    }

    D3D11_VIDEO_PROCESSOR_STREAM st{};
    st.Enable = TRUE;
    st.pInputSurface = iv;
    if (FAILED(vctx_->VideoProcessorBlt(vp_.Get(), bb->vpov.Get(), 0, 1, &st))) return kHwFail;

    const HRESULT hr = sc_->Present(0, presentFlags);
    if (hr == S_OK) return 1;
    if (hr == DXGI_STATUS_OCCLUDED || hr == DXGI_ERROR_WAS_STILL_DRAWING) return 0;
    return kHwFail;  // DEVICE_REMOVED / DEVICE_RESET 포함
}

// ---------------------------------------------------------------------------
// CPU 경로: swscale(BGRA) -> GDI StretchDIBits
// ---------------------------------------------------------------------------
int Video::presentSw() {
    AVFrame* f = frame_.get();
    if (f->format == AV_PIX_FMT_D3D11 || f->format < 0) return kErrRender;

    RECT rc{};
    if (!GetClientRect(hwnd_, &rc)) return kErrRender;
    const int cw = rc.right - rc.left;
    const int ch = rc.bottom - rc.top;
    if (cw <= 0 || ch <= 0) return 0;

    int dw = 0, dh = 0;
    displaySize(f, dw, dh);
    const Fit fit = fitRect(cw, ch, dw, dh);

    AVPixelFormat sf = static_cast<AVPixelFormat>(f->format);
    bool full = (f->color_range == AVCOL_RANGE_JPEG);
    switch (sf) {  // 구형 JPEG 범위 포맷은 일반 포맷 + 풀레인지로 정규화
        case AV_PIX_FMT_YUVJ420P: sf = AV_PIX_FMT_YUV420P; full = true; break;
        case AV_PIX_FMT_YUVJ422P: sf = AV_PIX_FMT_YUV422P; full = true; break;
        case AV_PIX_FMT_YUVJ444P: sf = AV_PIX_FMT_YUV444P; full = true; break;
        case AV_PIX_FMT_YUVJ440P: sf = AV_PIX_FMT_YUV440P; full = true; break;
        default: break;
    }
    const ColorInfo ci = colorOf(f);
    const int cs = ci.bt709 ? SWS_CS_ITU709 : SWS_CS_ITU601;

    // 목적지 크기(레터박스 영역)로 직접 스케일해 StretchDIBits 는 1:1 로 복사한다
    SwsKey key;
    key.sw = f->width; key.sh = f->height; key.fmt = sf;
    key.dw = fit.w; key.dh = fit.h; key.cs = cs; key.full = full;
    SwsContext* old = sws_.release();  // getCachedContext 가 old 를 해제할 수 있음
    sws_.reset(sws_getCachedContext(old, f->width, f->height, sf, fit.w, fit.h, AV_PIX_FMT_BGRA,
                                    SWS_BILINEAR, nullptr, nullptr, nullptr));
    if (!sws_) { swsKey_ = SwsKey{}; return kErrRender; }
    if (!(key == swsKey_)) {
        sws_setColorspaceDetails(sws_.get(), sws_getCoefficients(cs), full ? 1 : 0,
                                 sws_getCoefficients(SWS_CS_DEFAULT), 1, 0, 1 << 16, 1 << 16);
        swsKey_ = key;
    }

    // DIB 스트라이드: 32 바이트 정렬 (BITMAPINFO 의 biWidth = stride / 4 로 알려준다)
    const int stride = (fit.w * 4 + 31) & ~31;
    const size_t need = static_cast<size_t>(stride) * static_cast<size_t>(fit.h) + 64;
    if (dib_.size() < need) dib_.resize(need);
    uint8_t* dstData[4] = {dib_.data(), nullptr, nullptr, nullptr};
    const int dstLs[4] = {stride, 0, 0, 0};
    const int rows = sws_scale(sws_.get(), reinterpret_cast<const uint8_t* const*>(f->data), f->linesize, 0,
                               f->height, dstData, dstLs);
    if (rows != fit.h) return kErrRender;

    DcLease lease(hwnd_);
    if (!lease.dc) return kErrRender;

    // 레터박스 검정 막대
    if (fit.y > 0) PatBlt(lease.dc, 0, 0, cw, fit.y, BLACKNESS);
    if (fit.y + fit.h < ch) PatBlt(lease.dc, 0, fit.y + fit.h, cw, ch - (fit.y + fit.h), BLACKNESS);
    if (fit.x > 0) PatBlt(lease.dc, 0, fit.y, fit.x, fit.h, BLACKNESS);
    if (fit.x + fit.w < cw) PatBlt(lease.dc, fit.x + fit.w, fit.y, cw - (fit.x + fit.w), fit.h, BLACKNESS);

    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = stride / 4;
    bmi.bmiHeader.biHeight = -fit.h;  // top-down
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;
    const int lines = StretchDIBits(lease.dc, fit.x, fit.y, fit.w, fit.h, 0, 0, fit.w, fit.h, dib_.data(),
                                    &bmi, DIB_RGB_COLORS, SRCCOPY);
    return (lines == 0 || lines == GDI_ERROR) ? kErrRender : 1;
}

}  // namespace

// ---------------------------------------------------------------------------
// C 익스포트 (__cdecl)
// ---------------------------------------------------------------------------
extern "C" __declspec(dllexport) void* __cdecl vid_open(void* hwnd, int software) {
    try {
        HWND h = static_cast<HWND>(hwnd);
        if (!h || !IsWindow(h)) return nullptr;
        std::unique_ptr<Video> v(new (std::nothrow) Video(h));
        if (!v || !v->open(software != 0)) return nullptr;
        return v.release();
    } catch (...) {
        return nullptr;
    }
}

extern "C" __declspec(dllexport) int __cdecl vid_push(void* ctx, const unsigned char* bytes, int size,
                                                       int64_t pts, int present, int* w, int* h) {
    if (!ctx) return kErrArg;
    try {
        return static_cast<Video*>(ctx)->push(bytes, size, pts, present, w, h);
    } catch (...) {
        return kErrState;
    }
}

extern "C" __declspec(dllexport) void __cdecl vid_close(void* ctx) {
    try {
        delete static_cast<Video*>(ctx);
    } catch (...) {
    }
}

extern "C" __declspec(dllexport) int __cdecl vid_mode(void* ctx) {
    return ctx ? static_cast<Video*>(ctx)->mode() : 0;
}
