# zdmcpterm Windows 포트 진행 기록

`feature/windows` 브랜치에서 진행하는 Windows 버전 작업의 결정, 구조, 검증 결과를 기록합니다. macOS 앱(`Sources/`)은 그대로 두고, Windows 앱은 같은 저장소의 `windows/` 아래에 둡니다(모노레포).

## 1. 방향 (A안)

| 항목 | 선택 |
| :--- | :--- |
| 언어/런타임 | C# / .NET 10 |
| 터미널 엔진 | `libghostty-vt` 1.0.2 (C ABI, MIT) — 화면 상태, VT 파싱, 스크롤백, 텍스트 추출 |
| 렌더링 | 자체 렌더러 (`libghostty-vt`는 렌더러를 포함하지 않음) |
| 한글 입력 | 자체 IME 처리 (IMM32 조합 이벤트) |
| PTY | 번들 ConPTY (`Microsoft.Windows.Console.ConPTY` NuGet: `conpty.dll` + `OpenConsole.exe`) |
| Core | Swift `ZDMCPTermCore`를 C#으로 포팅, macOS 테스트를 수용 기준으로 삼음 |
| UI | WPF (아래 결정 1) |
| MCP 서버 | macOS `MCPHTTPServer`를 `TcpListener`로 직접 포팅 (아래 결정 2) |

## 2. 결정 기록

### 결정 1. UI는 WPF

- 창 하나가 HWND 하나라서 `HwndSource.AddHook`으로 `WM_IME_STARTCOMPOSITION`/`WM_IME_COMPOSITION`/`WM_IME_ENDCOMPOSITION`을 직접 받을 수 있습니다. 직접 그리는 터미널 표면에서 조합 중인 글자를 표시하고 후보창 위치를 지정하려면 이 경로가 필요합니다.
- 터미널 표면은 `GlyphRun`/`DrawingVisual`로 그리고, 승인 다이얼로그 같은 오버레이도 같은 비주얼 트리에 올라가므로 자식 HWND를 섞을 때 생기는 airspace 문제가 없습니다.
- 대안이었던 WinUI 3는 직접 그린 표면에 IME를 붙이려면 `CoreTextEditContext` 계열이 필요한데, 데스크톱(비 UWP) 앱에서의 동작은 확인하지 않았습니다 [미확인]. 이 불확실성을 첫 GUI 스파이크에 걸지 않으려고 WPF를 택했습니다.
- 위험: 여러 터미널을 동시에 다시 그릴 때 WPF 렌더링 성능은 아직 측정하지 않았습니다. GUI 스파이크에서 측정하고, 부족하면 D3D 표면(`D3DImage`)으로 바꿉니다.

### 결정 2. MCP 서버는 공식 C# SDK 대신 macOS 구현을 그대로 포팅

초기 리서치 보고서는 공식 C# MCP SDK를 권했지만, 다음 이유로 macOS의 수작업 서버를 `TcpListener` 위에 그대로 옮기기로 했습니다.

- macOS와 같은 프로토콜 버전(2025-03-26), 같은 세션 처리, 같은 GET SSE 응답, 같은 Host/Origin 루프백 검사, 같은 상수 시간 bearer 비교를 유지해야 두 플랫폼의 MCP 클라이언트 설정과 동작이 같아집니다.
- 같은 요청/응답 픽스처로 두 구현을 함께 검증할 수 있습니다.
- `HttpListener`는 `http.sys` URL ACL이 필요할 수 있고, Kestrel은 이 용도에 비해 큽니다.
- 대가: 프로토콜 개정을 직접 따라가야 합니다. macOS 쪽이 SDK로 옮겨 가면 이 결정을 다시 봅니다.

### 결정 3. `libghostty-vt`는 공식 사전 빌드 바이너리를 사용

- `ghostty-org/ghostty`의 `vt-1.0.2` 릴리스에 서명된 Windows DLL(`aarch64-windows-gnu`, `x86_64-windows-gnu`)과 Apple xcframework가 있습니다. Zig 툴체인 없이 빌드할 수 있어, 초기 보고서의 "Windows 사전 빌드 바이너리 [미확인]" 항목은 해소되었습니다.
- `scripts/windows-fetch-native.sh`가 SHA-256을 고정해 내려받고, `minisign`이 있으면 서명도 검증해 `windows/native/<rid>/`에 풉니다(저장소에는 넣지 않음).
- macOS용으로는 xcframework의 정적 라이브러리를 `libghostty-vt.dylib`로 묶어, 엔진 테스트를 Mac에서도 돌립니다.

## 3. 구조

```
windows/
  Directory.Build.props        호스트 RID로 빌드, ConptyNativePlatform 설정
  global.json                  .NET 10 SDK, Microsoft.Testing.Platform
  ZDMCPTerm.slnx
  src/ZDMCPTerm.Core/
    Native/GhosttyVt.cs        libghostty-vt P/Invoke (LibraryImport)
    Native/Win32.cs            ConPTY, CreateProcessW, Job Object
    Terminal/TerminalEngine.cs libghostty-vt 터미널 하나 (스레드 안전 래퍼)
    Terminal/ConPtyProcess.cs  의사 콘솔 안의 프로그램 (macOS CPTYHelper 대응)
    Terminal/LocalTerminalSession.cs  ConPtyProcess ↔ TerminalEngine 연결
    Terminal/WindowsCommandLine.cs    명령줄 인용, 환경 블록
  tests/ZDMCPTerm.Core.Tests/  xunit.v3
  native/                      (git 제외) libghostty-vt 바이너리
  vm.local.env                 (git 제외) VM 접속 정보
```

## 4. 빌드와 테스트

- Mac: `cd windows && dotnet test ZDMCPTerm.slnx` — 엔진·명령줄 테스트를 실행하고 Windows 전용 테스트는 건너뜁니다.
- Windows VM: `scripts/windows-vm.sh test` — `windows/`를 VM으로 보내 빌드하고 전체 테스트를 실행합니다. `-showLiveOutput`을 덧붙이면 테스트 로그(ConPTY 원시 출력 등)가 보입니다.
- VM 접속 정보는 환경 변수 `ZD_WIN_VM`(`user@host`) 또는 `windows/vm.local.env`로 줍니다. 공개 저장소로 나가므로 스크립트에 주소를 적지 않습니다.
- GUI 확인용으로 `launch`(예약 작업으로 데스크톱 세션에서 실행)와 `screenshot`(Mac에서 VMware Fusion 창 캡처)이 있습니다.

## 5. 검증 결과 (2026-12-07, 헤드리스 스파이크)

환경: Windows 11 ARM64 build 26300 (VMware Fusion), .NET SDK 10.0.404, OpenSSH 9.5p2.

| 테스트 | 결과 |
| :--- | :--- |
| 엔진: 포매터 예제, 한글 와이드 문자, 뷰포트/스크롤백, 스크롤, DA1·DSR 응답, OSC 0/7, 리사이즈 | Mac·Windows 통과 |
| 명령줄 인용, 환경 블록 | Mac·Windows 통과 |
| `cmd /c echo` 출력이 화면에 도달 (번들 ConPTY, inbox ConPTY 각각) | 통과 |
| 번들 경로가 실제로 `arm64\OpenConsole.exe`를 실행 | 통과 |
| 종료 코드 전달 (`exit 7`) | 통과 |
| Windows PowerShell 대화형 왕복 (프롬프트 대기 → 명령 → 출력 → `exit 3`) | 통과 |
| 한글 입력/출력 왕복 (UTF-8 입력 → PowerShell → 화면) | 통과 |
| 리사이즈가 프로그램에 전달 (`[Console]::WindowWidth`가 101x31) | 통과 |
| `Kill`이 손자 프로세스까지 종료 (Job Object) | 통과 |
| `Dispose`가 프로그램 종료 (2 ms) | 통과 |
| `ssh.exe` 호스트 키 확인 프롬프트가 화면에 표시, `no` 응답 시 종료 코드 255 | 통과 |

VM에서 31개 테스트를 4회 연속 실행해 모두 통과했고, 실행 뒤 남은 `OpenConsole`/`powershell`/`ssh` 프로세스는 없었습니다. 이것은 헤드리스 검증이며 창, 렌더링, 키보드, 한글 IME 조합은 아직 검증하지 않았습니다.

### ConPTY 원시 출력 (`cmd /c echo hello-conpty`)

```
번들 (OpenConsole 1.25.261109001):
\e[1t\e[c\e[?1004h\e[?9001h\e[?7l\e[?7hhello-conpty\r\n\e[?1004l\e[?9001l

inbox (conhost, build 26300):
\e[?9001h\e[?1004h\e[?25l\e[2J\e[m\e[Hhello-conpty\r\n\e]0;C:\WINDOWS\system32\cmd.exe\x07\e[?25h\e[?9001l\e[?1004l
```

- 번들 ConPTY는 시작할 때 DA1(`\e[c`)을 묻습니다. `TerminalEngine.ReplyToPty` → `ConPtyProcess.Write` 경로로 응답합니다.
- 둘 다 win32-input-mode(`?9001h`)와 포커스 이벤트(`?1004h`)를 켭니다. GUI 단계에서 키 입력을 일반 VT로 보낼지 win32-input-mode로 보낼지 정하고, 포커스 변화 시 `\e[I`/`\e[O`를 보냅니다.
- inbox는 화면을 지우고 제목(OSC 0)을 보내지만 번들은 보내지 않습니다.

### 겪은 함정

- `ConptyNativePlatform`을 프로젝트 파일에 두면 NuGet props가 먼저 평가되어 `OpenConsole.exe`가 복사되지 않고, `conpty.dll`은 오류 없이 inbox `conhost.exe`로 대체 실행합니다. `Directory.Build.props`로 옮겼고 `BundledConPtyRunsOpenConsole` 테스트가 이를 지킵니다.
- PowerShell 7에서 Windows PowerShell을 띄우면 상속된 `PSModulePath` 때문에 PSReadLine을 불러오지 못합니다. 테스트에서는 이 변수를 지웁니다. 앱 셸 실행 시 환경 정리 규칙은 셸 프로필 작업에서 정합니다.
- .NET 10 SDK에서는 VSTest 경로로 `dotnet test`를 돌릴 수 없어 `global.json`에서 Microsoft.Testing.Platform을 지정했습니다.

## 6. 다음 단계

1. GUI 스파이크: WPF 창, 터미널 표면 렌더링, IMM32 한글 조합, 터미널 위 오버레이. 한글 IME는 사람이 직접 입력해 확인합니다(한글 직후 Ctrl+C, vim에서 조합 중 Esc, 빠른 입력, 한/영 전환 직후 단축키).
2. Core 포팅: 모델과 `WorkspaceStore`(macOS `workspace.json` 픽스처) → 라우터와 MCP 서버 → macOS 테스트 이식.
3. UI 셸, Windows 전용 기능(셸 통합 cwd, PowerShell/cmd 위험 패턴, Focus Context, 알림), 패키징.
