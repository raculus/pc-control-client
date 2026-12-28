# pc-control-client

> [!NOTE]
> 구조 변경(Unpackaged WinUI 3 전환 및 워치독/보안 기능 추가 등)으로 인해 **Microsoft Store 버전은 더 이상 업데이트하지 않기로 결정**했습니다.
> 기존 Microsoft Store 페이지는 구버전(MSIX)이며, 최신 버전은 이 저장소에서 직접 빌드하거나 배포본을 사용해주세요.

<img width="538" height="809" alt="스크린샷 2026-09-26 213958" src="https://github.com/user-attachments/assets/6c663a7a-270f-4312-ab32-757e7b31a652" />

[pc-control-server](https://github.com/raculus/pc-control-server)와 함께 사용하는 **C# WinUI 3** 데스크톱 클라이언트입니다.

## 주요 기능

- **사용시간 및 남은시간 표시**: 서버 상태 폴링을 통한 실시간 표시
- **남은시간 알림**: 토스트 알림 및 음성 안내 포함
- **일시정지 잠금 화면**: `PauseLockWindow`를 통한 잠금 처리
- **채팅 및 트레이 아이콘**: 알림 클릭으로 채팅 패널 열기, 시스템 트레이 지원
- **서버 자동 탐색 및 프로세스 모니터링**: 네트워크 내 서버 탐색 및 실행 프로세스 감시
- **워치독 및 변조 방지**: `pc-control-watchdog` 연동, 프로세스 보호, DPAPI/Ed25519/TOTP 기반 보안 처리

## 실행 요구 사항 (종속성)

- **OS**: Windows 10 (1809 / 빌드 17763) 이상, 64비트(`x64`)
- **[.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)** — 미설치 시 실행하면 다운로드 팝업이 자동으로 표시됩니다.
- **[Windows App Runtime (x64)](https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads)** — 미설치 시 실행하면 다운로드 팝업이 자동으로 표시됩니다. (`Microsoft.WindowsAppSDK` `2.5.1` 기준)
- **[Microsoft Visual C++ 2015–2022 Redistributable (x64)](https://aka.ms/vs/17/release/vc_redist.x64.exe)** — 필요 시 설치해 주세요.

## 빌드 및 배포 방법

- **솔루션 / 프레임워크**: `pc-control-client.slnx` (`net8.0-windows10.0.19041.0`, `x86` / `x64` / `ARM64`)
- **패키징**: Unpackaged (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=false`, Framework-dependent 배포)

```powershell
# 디버그 빌드
dotnet build pc-control-client.slnx -p:Platform=x64 -c Debug

# 릴리즈 배포 (경량 Framework-dependent)
dotnet publish pc-control-client\pc-control-client.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained false -o .\publish\win-x64
```

> Release 빌드/퍼블리시 시 `pc-control-watchdog` 출력 파일과 WinUI 리소스(`*.xbf`, `pc-control-client.pri`)가 자동으로 포함되며, 미설치된 .NET / Windows App Runtime은 실행 시 다운로드 안내 팝업(`OnNoMatch_ShowUI`)이 표시됩니다.

## 구버전 (업데이트 중단)

- [Microsoft Store (구버전, 업데이트 중단)](https://get.microsoft.com/installer/download/9ncf9p81vdz6?referrer=appbadge)
