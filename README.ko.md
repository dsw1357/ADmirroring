# admirroring

**Windows용 적응형 Android USB 미러링 및 입력 제어 프로그램**

[English](README.md) · [설치 안내](INSTALL.md) · [소스 빌드](BUILD.md) · [라이선스](LICENSE)

admirroring은 모바일 게임과 지연에 민감한 작업을 위한 실험적 데스크톱 미러링 앱입니다. WPF, Rust, C++, FFmpeg, D3D11과 수정된 scrcpy 서버를 사용합니다. 일반적인 미러링에는 루팅이 필요하지 않습니다.

![고급 설정](docs/images/settings.png)

![GPU headroom mode](docs/images/gpu-headroom.png)

## 특징

- **GPU 여유 확보:** 지원 기기의 GPU 사용률, 클럭 상한, 열 상태, 상대 지연을 종합해 미러링 해상도와 FPS를 단계적으로 조절하고 안정 후 복구합니다.
- **게임 자동 인식:** Android GameManager가 지원하는 전면 게임에 FPS 상한을 요청하며, 종료·전환 시 자신이 변경한 설정을 안전하게 복원합니다.
- **저지연 영상 처리:** D3D11VA 하드웨어 디코딩 및 소프트웨어 대체 경로, 제한된 입력/영상 대기열, 상대 지연·디코딩 상태 진단.
- **시각 키 편집:** 영상 위 직접 키 배치, WASD 이동 스틱, 별도 카메라 스틱과 위치 표시 오버레이.
- **오토클릭·터치 매크로:** 1ms 단위 간격 설정, 누르기·떼기·이동 단계 편집, 터치 녹화, 최대 10개 터치 포인터, 프리셋, 추가 입력이 없을 때 반복, 상단 버튼으로 취소. 녹화 중 기기 입력 전달은 선택 사항입니다.
- **기타:** PC 오디오, 홈·뒤로·최근 앱, 전체 화면, 화면 끄기, 기본 QtScrcpy 클릭 및 WASD 키맵 가져오기.

![터치 매크로](docs/images/touch-macro.png)

## 요구사항

- Windows 11 x64 권장, Direct3D 11 지원 그래픽 드라이버
- .NET 10 Desktop Runtime 내장 (별도 설치 불필요)
- Android 10 이상을 기본 대상으로 하며 USB 디버깅과 H.264 인코더 필요
- USB 데이터 케이블, 디버깅 허용
- Android SDK Platform-Tools 및 지정 FFmpeg LGPL 공유 빌드 별도 설치

실기기 검증은 갤럭시 Z Fold7에서 수행했습니다. 일반 화면 비율의 해상도 계산 검증은 통과했으나 모든 기기·인코더에 대한 호환성 보증은 아닙니다.

## 설치 및 실행

1. [Releases](../../releases)에서 Windows x64 ZIP을 내려받고 전체 압축을 쓰기 가능한 폴더에 풉니다.
2. **admirroring.exe**를 실행합니다. .NET 10 런타임이 포함되어 있습니다.
3. 최초 실행에 ADB가 없으면 앱의 Android SDK 약관 안내를 확인하고 동의합니다. 앱이 공식 배포처에서 ADB 및 LGPL FFmpeg를 다운로드하고 SHA-256 검증 후 자동 설치합니다. PowerShell, 별도의 런타임 설치 및 DLL 복사는 필요 없습니다.
4. USB 디버깅을 허용한 기기를 연결하고 미러링 시작을 누릅니다. 다음 실행부터 설치된 구성요소를 재사용합니다.

최초 실행 시 약 91MB의 추가 다운로드를 위해 인터넷 연결이 필요합니다. 다운로드 실패 시 새로 고침으로 재시도합니다. 일부 PC에는 제조사 USB 드라이버가 필요할 수 있습니다. 자세한 내용은 [INSTALL.md](INSTALL.md)를 참조하세요.

## 주의사항

- 상대 지연은 전체 입력-화면 지연이 아닙니다. 경쟁 앱 대비 절대 성능이 검증되었다는 의미가 아닙니다.
- GPU 센서·게임 모드 지원 여부는 기기마다 다릅니다. FPS 요청과 실제 게임 FPS는 다를 수 있으며 게임 해상도 배율은 게임 재시작이 필요한 경우가 있습니다.
- 1ms 단위 설정이 실제 클릭/터치 1ms를 보장하는 것은 아닙니다. 앱 및 게임 이용 정책을 준수하세요.
- 초기 버전은 Windows USB 단일 기기 중심입니다. 무선 연결 전용 UI, 다중 기기 그룹 제어, 영상 녹화, 파일 전송 및 클립보드 동기화는 지원하지 않습니다.
- 서명되지 않은 실험적 프로그램입니다. 체크섬과 소스를 확인하고 사용하세요.

## 자유 배포 및 기여

원본 admirroring 소스는 [Apache License 2.0](LICENSE)을 적용합니다. 해당 라이선스 조건에 따라 자유로운 이용, 수정, 상업적 이용과 재배포를 허용합니다. 수정된 scrcpy 서버는 동일한 Apache-2.0 고지를 유지합니다. FFmpeg 및 Android SDK Platform-Tools는 업스트림에서 별도로 설치하며 해당 라이선스가 적용됩니다. [제3자 고지](THIRD_PARTY_NOTICES.md)와 [빌드 안내](BUILD.md)를 참고하세요.

[Genymobile/scrcpy](https://github.com/Genymobile/scrcpy/tree/v3.3.3), [QtScrcpy](https://github.com/barry-ran/QtScrcpy), [FFmpeg](https://ffmpeg.org/)에 감사드립니다. admirroring은 이들 프로젝트의 공식 제품이 아닙니다.
