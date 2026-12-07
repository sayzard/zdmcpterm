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

- 처음에는 `HwndSource.AddHook`으로 `WM_IME_*` 메시지를 직접 받을 수 있다고 봤지만, IME 프로브 결과 WPF에서는 이 메시지가 오지 않습니다(WPF는 TSF를 씀). 한글 입력은 커서 위치에 둔 숨긴 TextBox로 받습니다(6절).
- 터미널 표면은 `GlyphRun`/`DrawingVisual`로 그리고, 승인 다이얼로그 같은 오버레이도 같은 비주얼 트리에 올라가므로 자식 HWND를 섞을 때 생기는 airspace 문제가 없습니다.
- 대안이었던 WinUI 3는 직접 그린 표면에 IME를 붙이려면 `CoreTextEditContext` 계열이 필요한데, 데스크톱(비 UWP) 앱에서의 동작은 확인하지 않았습니다 [미확인]. 이 불확실성을 첫 GUI 스파이크에 걸지 않으려고 WPF를 택했습니다.
- 렌더링 성능: GUI 스파이크에서 출력 폭주 중 전체 다시 그리기를 측정했고, 창이 처리량을 거의 늦추지 않아 `D3DImage`로 바꾸지 않습니다(7절). 여러 터미널을 한 화면에 띄우는 경우는 UI 셸 단계에서 다시 측정합니다.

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
    Terminal/TerminalEngine.cs libghostty-vt 터미널 하나 (스레드 안전 래퍼, 키·포커스 인코딩)
    Terminal/KeyInput.cs       플랫폼 중립 키 입력 (키, 수정자, 텍스트)
    Terminal/TerminalRenderState.cs  렌더 상태 → 스냅샷 복사 (바뀐 행만)
    Terminal/TerminalSnapshot.cs     UI 스레드가 읽는 화면 사본 (행별 버전, 커서, 색)
    Terminal/ConPtyProcess.cs  의사 콘솔 안의 프로그램 (macOS CPTYHelper 대응)
    Terminal/LocalTerminalSession.cs  ConPtyProcess ↔ TerminalEngine 연결
    Terminal/WindowsCommandLine.cs    명령줄 인용, 환경 블록
  src/ZDMCPTerm.App/           WPF GUI 스파이크: 창 하나, 세션 하나 (7절)
    Terminal/TerminalView.cs   터미널 표면 (행별 DrawingVisual, 커서·조합 오버레이, IME TextBox)
    Terminal/RowPainter.cs     스냅샷 행 → 배경 + GlyphRun
    Terminal/FontSet.cs        고정폭 글꼴과 글자별 대체 글꼴, 디바이스 픽셀 셀 크기
    Terminal/KeyMapper.cs      WPF 키 → KeyInput (AltGr, 키보드 배열 반영)
    Terminal/RenderStats.cs    프레임 시간 로그
  tests/ZDMCPTerm.Core.Tests/  xunit.v3
  tools/ImeProbe/              WPF 한글 IME 이벤트 기록기 (6절)
  tools/KeyDriver/             실행 중인 앱 창에 SendInput으로 키 입력 (VM 자동 확인용)
  native/                      (git 제외) libghostty-vt 바이너리
  vm.local.env                 (git 제외) VM 접속 정보
```

## 4. 빌드와 테스트

- Mac: `cd windows && dotnet test ZDMCPTerm.slnx` — 엔진·명령줄 테스트를 실행하고 Windows 전용 테스트는 건너뜁니다.
- Windows VM: `scripts/windows-vm.sh test` — `windows/`를 VM으로 보내 빌드하고 전체 테스트를 실행합니다. `-showLiveOutput`을 덧붙이면 테스트 로그(ConPTY 원시 출력 등)가 보입니다.
- VM 접속 정보는 환경 변수 `ZD_WIN_VM`(`user@host`) 또는 `windows/vm.local.env`로 줍니다. 공개 저장소로 나가므로 스크립트에 주소를 적지 않습니다.
- GUI 확인용 명령:
  - `launch <exe> [args]`: 예약 작업으로 로그인된 데스크톱 세션에서 실행합니다(SSH 세션에서는 창이 보이지 않음).
  - `drive <steps...>`: `tools/KeyDriver`로 앱 창에 키를 보냅니다. 예: `drive hangul:on keys:gksrmf hangul:off text:dir key:Enter chord:Ctrl+C`. 키마다 앱이 포그라운드인지 확인하고, 아니면 멈춥니다.
  - `guest-screenshot <png>`: VM 안에서 화면을 캡처해 가져옵니다. 창이 없는 `conhost --headless`로 실행해 앱의 포그라운드를 뺏지 않습니다. Mac 쪽 `screenshot`은 VMware 창이 가려져 있으면 갱신이 멈춘 화면을 줍니다.
  - `build`/`test`는 빌드 전에 이 빌드 디렉터리에서 실행된 앱을 종료합니다(실행 중인 앱이 `OpenConsole.exe`를 잠가 빌드가 실패하므로).
- 앱 옵션: `zdmcpterm.exe --trace`(키·IME 이벤트 기록), `--command "<명령줄>"`, `--size 1600x1000`, `--font-size 14`, `--exit-on-end`, `--headless 164x47`(창 없이 같은 명령 실행, 비교 기준). 로그는 `%LOCALAPPDATA%\zdmcpterm-spike\render.log`.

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

VM에서 31개 테스트를 4회 연속 실행해 모두 통과했고, 실행 뒤 남은 `OpenConsole`/`powershell`/`ssh` 프로세스는 없었습니다. 이것은 헤드리스 검증이며, 창·렌더링·키보드·한글 IME 조합은 7절의 GUI 스파이크에서 확인했습니다.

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

## 6. IME 프로브 결과 (2026-12-07, 합성 입력)

`windows/tools/ImeProbe`는 직접 그린 WPF 요소가 한국어 IME(Windows 11 기본 Microsoft 한국어 IME, TSF)에서 받는 이벤트를 시각과 함께 기록합니다. `--drive`는 SendInput으로 시나리오를 입력하는데, SendInput은 포그라운드 창으로 가므로 키마다 포그라운드가 프로브인지 확인하고 아니면 멈춥니다. 예약 작업으로 띄운 창은 포그라운드 잠금에 걸리므로, 포그라운드가 보이지 않는 창일 때에 한해 Alt 키를 한 번 보내 잠금을 풉니다.

| 방식 | "한글 입력"(25 ms, 80 ms 간격) | 조합 중 Ctrl+C / Esc / Enter / ← | 조합 취소(Backspace) |
| :--- | :--- | :--- | :--- |
| 직접 그린 요소 + WPF 기본 TSF | **깨짐**: 한ㄱㅡㄹ 입ㄹㅕㄱ | 확정 → 키 순서 맞음 | 이벤트 없음 (조합 표시를 지울 시점을 모름) |
| 직접 그린 요소 + IMM32 연결 (AvalonEdit 방식) | **조합 안 됨**: 한글 모드인데 g, k, s가 그대로 들어옴 | — | — |
| 숨긴 TextBox | 한·글·입·력 정상 (2 ms 간격도 정상) | 확정 → 키 순서 맞음 | 빈 문자열 확정(TextInput)으로 옴 |
| 숨긴 TextBox + 확정 후 비우기 | 정상 (비우기가 다음 조합을 깨지 않음) | 확정 → 키 순서 맞음 | 위와 같음 |

결정: 터미널 표면이 포커스를 가지면 실제 포커스는 커서 위치의 투명한 TextBox에 둡니다.

- `PreviewKeyDown`에서 `Key.ImeProcessed`가 아닌 키 중 터미널 키(Enter, Esc, Backspace, Tab, 방향키, 기능키, Ctrl/Alt 조합, Space)는 직접 VT로 인코딩해 보내고 처리됨으로 표시합니다. 그래야 TextBox가 Ctrl+C를 복사로, Space를 삽입으로 처리하지 않습니다.
- 인쇄 가능한 문자와 IME 확정 글자는 `TextInput`으로 받아 보냅니다. 키보드 배열을 따르는 경로입니다.
- 조합 중인 글자는 `TextInputUpdate`의 `CompositionText`로 받아 표면에 직접 그립니다. 빈 문자열 확정이 오면 지웁니다.
- 조합 객체는 시작·갱신·확정마다 달라 객체로 추적할 수 없으므로 "조합 중" 플래그 하나로 추적하고, 조합이 없을 때 Background 우선순위로 TextBox를 비웁니다.
- 키 입력 방식: 두 ConPTY 모두 win32-input-mode(`?9001h`)를 켜지만 `libghostty-vt`에는 해당 인코더가 없습니다. 일반 VT로 보내고 ConPTY가 변환하게 둡니다(아래 "키 인코딩" 참고). 포커스 보고(`?1004`)는 `focus.h` 인코더를 씁니다.

### 키 인코딩 (2026-12-07, `ConsoleProgramsReceiveEncodedKeys`)

PowerShell `ReadKey` 루프를 ConPTY 안에서 돌려, 인코더가 만든 바이트가 콘솔 프로그램에 어떤 키로 도착하는지 두 ConPTY에서 확인했습니다.

| 입력 | 인코딩 | 번들 ConPTY | inbox ConPTY |
| :--- | :--- | :--- | :--- |
| ↑, Ctrl+→, F5, Delete, Enter, Backspace, Esc | 기존 VT (`\e[A`, `\e[1;5C`, `\e[15~` …) | 올바른 콘솔 키 | 올바른 콘솔 키 |
| Ctrl+C | `0x03` | Ctrl+C | Ctrl+C |
| Alt+x | `\ex` | Alt+X | Alt+X |
| CSI u (kitty·modifyOtherKeys 방식) | `\e[91;5u` (Ctrl+[) | ESC, `[`, `9`, `1`, `;`, `5`, `u`가 각각 키 하나로 들어옴 | 아무 키도 오지 않음 |

- 그래서 ConPTY 세션의 엔진은 `LegacyKeysOnly = true`로 둡니다. 프로그램이 kitty 키 프로토콜이나 modifyOtherKeys를 켜도 기존 VT로만 인코딩하고, 그래도 CSI u가 나오는 키는 보내지 않습니다.
- 예외: Ctrl+[는 기존 VT 표에 없어 인코더가 `\e[91;5u`를 만듭니다. `LegacyKeysOnly`에서는 ESC(`0x1B`)로 바꿔 보냅니다.
- Mac에서 테스트할 때 주의할 점: `ghostty_key_encoder_set_from_terminal`이 옵션을 초기화하므로 `macos_option_as_alt`는 그 뒤에 매번 다시 설정해야 Alt 조합이 인코딩됩니다.

이 결과는 합성 입력입니다. 실제 키보드로 같은 시나리오(한글 직후 Ctrl+C, vim에서 조합 중 Esc, 빠른 입력, 한/영 전환 직후 단축키)를 사람이 확인해야 합니다. `ImeProbe --mode textboxclear`를 VM에서 띄우고 직접 입력한 로그(`%LOCALAPPDATA%\zdmcpterm-probe\`)로 확인할 수 있습니다.

## 7. GUI 스파이크 결과 (2026-12-07)

`src/ZDMCPTerm.App`은 창 하나에 로컬 세션 하나만 띄웁니다(탭, 설정 없음). 그리는 흐름은 다음과 같습니다.

1. ConPTY 읽기 스레드가 출력을 엔진에 넣고 프레임을 요청합니다. 요청은 플래그 하나로 합쳐지고, UI 스레드에서 `CompositionTarget.Rendering`에 한 번 연결됩니다.
2. `Rendering`에서 `TerminalRenderState.Capture`가 바뀐 행만 스냅샷에 복사합니다.
3. 행마다 `DrawingVisual` 하나를 두고, 버전이 바뀐 행만 다시 그립니다. 배경은 같은 색끼리 합치고, 글자는 글꼴·색이 같은 구간마다 `GlyphRun` 하나로 그립니다.
4. 커서와 IME 조합 글자는 별도 오버레이 비주얼에 그립니다. 커서가 깜빡여도 행은 다시 그리지 않습니다.

VM에서 확인한 것(KeyDriver 합성 입력과 VM 안 캡처):

- PowerShell 프롬프트, PSReadLine 색, 블록 커서, 키 입력과 명령 실행.
- 한글 출력: Cascadia Mono에 없는 글자는 맑은 고딕으로 대체되고 두 칸 폭으로 그려집니다.
- 한글 입력: "한글 입력"이 정상 확정되고, 조합 중인 글자가 커서 위치에 밑줄과 함께 그려집니다.

### 겪은 함정: 커서는 dirty 상태에 들어가지 않음

`libghostty-vt` 렌더 상태의 dirty 플래그는 행 내용만 반영합니다. 커서만 움직이거나 숨김/표시만 바뀌면 dirty가 아니어서, 처음 구현은 이전 커서를 계속 그렸습니다.

PSReadLine은 키마다 `?25l` → 글자 → 커서 이동 → `?25h`로 화면을 고칩니다. 프레임이 그 사이에 걸리면 커서가 숨은 상태로 남았고, IME 조합 글자는 확정된 글자 위(이전 커서 위치)에 그려졌습니다.

이제 `Capture`는 매번 커서를 읽고, 커서만 바뀌어도 스냅샷 버전을 올립니다(`FollowsTheCursorWhenNoRowChanges`).

### 렌더링 측정

환경: 위 VM, Release 빌드, WPF render tier 2(하드웨어), Cascadia Mono 14 DIP(셀 8.00x16.67 DIP), 번들 ConPTY.

- 같은 명령을 창에서 실행한 시간과 `--headless`(엔진만, 그리기 없음)로 실행한 시간을 비교했습니다.
- ms/frame은 UI 스레드의 캡처와 그리기 시간입니다. WPF 렌더 스레드 시간은 들어가지 않습니다.

| 작업 | 격자 | 창 | headless | ms/frame 평균 / p95 / 최대 | 전체 프레임 비율 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `type` 일반 텍스트 21.2 MB | 164x47 | 13.1 s | 12.78 s | 1.09 / 2.00 / 77 | 10033 / 10183 |
| `type` 색 텍스트 22.9 MB | 164x47 | 14.3 s | 13.70 s | 1.12 / 2.15 / 58 | 10635 / 10791 |
| 같은 색 텍스트, 글꼴 7 DIP | 328x91 | 13.9 s | 14.00 s | 2.56 / 4.11 / 32 | 4826 / 4842 |
| `dir /s C:\Windows\System32` | 164x47 | 2.8 s | 3.06 s | 1.28 / 3.76 / 67 | 1310 / 1330 |
| 대체 화면 전체 다시 쓰기 300회 (PowerShell) | 164x47 | 0.7 s | 0.52 s | 4.86 / 7.56 / 24 | 58 / 58 |

- 스크롤하는 출력은 거의 모든 프레임이 전체 다시 그리기입니다. 그래도 창 모드는 headless보다 0~5%만 느렸습니다. 처리량은 ConPTY(약 1.6 MB/s)가 정하고, 렌더러는 병목이 아닙니다.
- 셀 수가 3.9배인 격자에서 프레임 시간은 약 2.3배로, 60 Hz 예산(16.7 ms) 안에 넉넉히 들어갑니다. 최대값(수십 ms)은 첫 프레임(JIT, 글꼴 캐시)에서 나옵니다. 짧은 작업(마지막 행)의 평균이 높은 것도 같은 이유로 보입니다.
- 결론: `D3DImage`로 바꾸지 않습니다.
- 확인할 점:
  - 이 VM에서는 출력 폭주 중 `CompositionTarget.Rendering`이 초당 수백 회(최대 776회) 불려, 프레임이 화면 주사율에 묶이지 않습니다. 실제 하드웨어에서도 그렇다면 CPU를 아끼도록 프레임 간격을 직접 제한합니다.

### 남은 수동 확인

합성 입력으로는 실제 키보드 타이밍과 IME 전환을 완전히 재현할 수 없습니다. 실제 키보드로 다음을 확인해야 합니다.

- 한글 직후 Ctrl+C
- vim에서 조합 중 Esc
- 빠른 연속 입력
- 한/영 전환 직후 단축키

확인 방법: `zdmcpterm.exe --trace`로 실행하고 `render.log`의 `[input]` 줄을 봅니다.

## 8. 다음 단계

1. Core 포팅: 모델과 `WorkspaceStore`(macOS `workspace.json` 픽스처) → 라우터와 MCP 서버 → macOS 테스트 이식.
2. UI 셸: 탭/그룹, 설정, 승인 다이얼로그 오버레이. 터미널 여러 개를 한 화면에 띄울 때 렌더링을 다시 측정합니다.
3. 터미널 표면 보강: 선택과 복사, 스크롤백 탐색 UI, 마우스 보고, 붙여넣기(bracketed paste), 프레임 간격 제한.
4. Windows 전용 기능(셸 통합 cwd, PowerShell/cmd 위험 패턴, Focus Context, 알림), 패키징.
