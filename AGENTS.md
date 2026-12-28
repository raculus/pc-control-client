# AGENTS.md

## 프로젝트 개요

`pc-control-client`는 [pc-control-server](https://github.com/raculus/pc-control-server)와 연동하여 PC 사용시간과 남은시간을 표시하고, 임계 시점마다 토스트 및 음성 알림을 제공하는 **C# WinUI 3** 데스크톱 클라이언트입니다.

- **솔루션 / 프로젝트**: `pc-control-client.slnx`, `pc-control-client/pc-control-client.csproj`
- **런타임 / 프레임워크**: `net8.0-windows10.0.19041.0` (최소 Windows 10 `10.0.17763.0`)
- **UI / 패키징**: WinUI 3, `Microsoft.WindowsAppSDK` `2.5.1`, MSIX 단일 프로젝트 패키징
- **지원 플랫폼**: `x86`, `x64`, `ARM64`
- **기본 언어**: `ko-KR`

## 주요 파일 구조

```text
pc-control-client/
├── pc-control-client.slnx          # 솔루션 파일
├── README.md                       # 프로젝트 소개 및 스토어 링크
└── pc-control-client/
    ├── pc-control-client.csproj    # 빌드, NuGet, 리소스, 퍼블리시 설정
    ├── Package.appxmanifest        # MSIX 패키지 매니페스트 (StartupTask, 권한)
    ├── app.manifest                # Win32 호환성 및 PerMonitorV2 DPI 설정
    ├── App.xaml / App.xaml.cs      # 앱 진입점 및 MainWindow 실행
    ├── MainWindow.xaml             # UI 레이아웃 (280x380 고정)
    ├── MainWindow.xaml.cs          # UI 로직 및 StatusMonitorService 포함
    ├── AudioQPlayer.cs             # MP3 순차 재생 큐 (AudioQueuePlayer)
    ├── Logger.cs                   # 로컬 파일 로거 (SimpleLogger)
    ├── struct.cs                   # API 응답 DTO 및 JSON Source Generator 컨텍스트
    └── Assets/
        └── Sounds/                 # 음성 안내 MP3 (5분, 10분, 15분, 30분, 1시간, 남은시간, 남았습니다)
```

## 아키텍처 및 동작 흐름

1. **앱 시작**: `App.OnLaunched`에서 `MainWindow`를 생성·활성화합니다.
2. **창 설정**: `MainWindow`는 `280x380` 크기로 주 모니터 작업 영역의 우측 상단(`margin = 20`)에 배치되며, 최소화/최대화/리사이즈가 비활성화됩니다. 커스텀 타이틀바(`ExtendsContentIntoTitleBar`)를 사용합니다.
3. **상태 폴링 (`StatusMonitorService`)**:
   - 시작 시 `NetworkInterface`를 통해 활성 네트워크 어댑터의 MAC 주소를 추출합니다.
   - `DispatcherTimer`로 **30초마다** 서버 API를 호출해 상태를 가져옵니다.
   - 응답 수신 시 `StatusUpdated` 이벤트를 발생시키고, `DispatcherQueue.TryEnqueue`로 UI를 갱신합니다.
4. **알림 (`CheckAndNotify`)**:
   - 남은 시간이 설정된 임계값(`3600`, `1800`, `900`, `600`, `300`초) 이하로 내려가면 `AppNotificationManager` 토스트 알림과 `AudioQueuePlayer` 음성 안내(`남은시간.mp3` → `{시간}.mp3` → `남았습니다.mp3`)를 1회 실행합니다.
   - 남은 시간이 `임계값 + 30`초 이상으로 충전되면 알림 플래그가 자동 초기화됩니다.
5. **음성 재생 (`AudioQueuePlayer`)**:
   - `Windows.Media.Playback.MediaPlayer`와 `Queue<string>`을 이용해 `ms-appx:///Assets/Sounds/{fileName}` 리소스를 순차 재생합니다.
   - 볼륨은 `0`~`100` 정수를 `0.0`~`1.0`으로 변환해 적용합니다.
6. **로깅 (`SimpleLogger`)**:
   - MSIX 로컬 저장소(`ApplicationData.Current.LocalFolder\Logs`)에 스레드 안전하게 로그를 기록합니다.

## API 계약

- **요청**: `GET {BaseApiUrl}/api/client/status-by-mac?mac={TargetMac}`
- **응답 DTO (`ClientStatusResponse`, `struct.cs`)**:
  - `id` (`int`)
  - `name` (`string?`)
  - `remaining_seconds` (`int`)
  - `hours` (`int`)
  - `minutes` (`int`)
  - `should_shutdown` (`bool`)
  - `last_booted_at` (`string?`)

## 설정 및 매니페스트

- **서버 URL 저장**: `ApplicationData.Current.LocalSettings["BaseApiUrl"]` (기본값 `http://localhost:3000`). 좌측 상단 설정 버튼(Flyout)에서 변경·저장 후 즉시 재조회합니다.
- **시작 프로그램 등록**: `Package.appxmanifest`에 `windows.startupTask`(`TaskId="PCControlClientStartupId"`, `Enabled="true"`)가 선언되어 있습니다.
- **권한(Capabilities)**: `runFullTrust`, `internetClient`, `systemAIModels`

## 빌드 및 배포 참고

- `Debug` 빌드: `PublishReadyToRun=False`, `PublishTrimmed=False`, `AppxPackageSigningEnabled=False`
- `Release` 빌드: `PublishReadyToRun=True`, `PublishTrimmed=True`, `AppxPackageSigningEnabled=True` (지정된 인증서 지문 사용)
- `dotnet build pc-control-client.slnx -p:Platform=x64 -c Debug` 형태로 빌드합니다. (MSIX 및 WinUI 빌드는 Visual Studio 또는 Windows SDK Build Tools 환경 필요)

## 개발 시 주의사항

- **Trimming / JSON 직렬화**: `Release` 빌드에서 `PublishTrimmed=True`가 활성화되므로 새 DTO를 추가할 때는 반드시 `AppJsonContext`(`struct.cs`)에 `[JsonSerializable]`을 등록하세요.
- **닫기 동작**: `MainWindow.Window_Closed`에서 `args.Handled = true`로 종료를 막고 `presenter.Minimize()`로 최소화합니다.
- **음성 파일 리소스**: `Assets/Sounds/`에 새 MP3를 추가하면 `csproj`의 `Content` 및 `CopyToOutputDirectory=PreserveNewest` 구성을 확인하세요.
- **알려진 코드 특이점 (참고용)**:
  - `SimpleLogger.WriteToFile`: 파일명 포맷이 `yyyy-MM-DD`로 되어 있어 `DD`가 일(day)이 아닌 리터럴 문자로 출력됩니다. (정상 포맷은 `yyyy-MM-dd`)
  - `StatusMonitorService`: `Enable60Min` 속성은 있으나 `MainWindow.xaml`에는 30분/15분/10분/5분 체크박스만 있습니다.
  - `GetLocalMacAddress`: 어댑터를 찾지 못하면 하드코딩된 기본 MAC 주소(`d8:bb:c1:cd:2d:50`)를 반환하며, `catch` 블록에서 `throw ex;`를 사용합니다.
  - `MainWindow.OnStatusUpdated`: `TxtRemainingTime`은 `remaining.Hours`를 사용하므로 24시간 이상 남은 경우 표시가 잘릴 수 있습니다.
