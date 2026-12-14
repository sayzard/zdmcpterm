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
- 렌더링 성능(잠정): GUI 스파이크에서 출력 폭주 중 전체 다시 그리기를 측정했습니다(7절). 60 Hz 프레임 제한과 Grayscale 글자 렌더링을 적용하면 이 VM에서는 충분하므로 지금은 `D3DImage`로 바꾸지 않습니다. 비용이 창의 픽셀 면적에 비례하므로, 실제 하드웨어의 4K 전체 화면 측정 뒤 다시 판단합니다.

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

### 결정 4. 설정 파일은 `%LOCALAPPDATA%\zdmcpterm\`에 둠

- `workspace.json`, `mcp-auth.json`, `snapshots\`를 둡니다. 형식은 macOS와 같아서, macOS에서 내보낸 인벤토리나 `workspace.json`을 그대로 가져올 수 있습니다.
- Roaming이 아닌 Local을 씁니다. `mcp-auth.json`의 토큰이 도메인 로밍 프로필을 따라 다른 PC로 복사되지 않게 하기 위해서입니다.
- 사용자 프로필 아래의 상속 ACL(사용자, SYSTEM, Administrators)로 보호되므로 따로 ACL을 걸지 않습니다. macOS의 0700/0600은 Unix에서 테스트할 때만 적용합니다.
- 스파이크의 `%LOCALAPPDATA%\zdmcpterm-spike\`나 macOS 경로에서 옮겨 오는 마이그레이션은 하지 않습니다(옮길 사용자 데이터가 없음).

### 결정 5. 문자열 표와 JSON 형식은 macOS와 한 벌로 유지

- 번역은 `Sources/ZDMCPTermCore/Resources/{en,ko}.lproj/Localizable.strings`를 Core 어셈블리에 그대로 포함해 읽습니다. C# 파서는 1단계에서 `plutil` 변환 결과와 두 언어 1,038개 항목이 모두 같음을 확인했습니다. 3단계에서 Windows가 쓰는 위험 판정 문구 2개(`risk.*_pattern_unusable`)를 같은 표에 en/ko로 추가했습니다(macOS는 아직 쓰지 않음). printf 형식(`%@`, `%d`, `%llu`, `%.1f`, `%2$d` 같은 위치 지정)은 `PrintfFormat`이 처리합니다.
- `workspace.json`과 인벤토리 형식은 `Tests/Fixtures/workspace/`의 공용 픽스처로 양쪽 테스트가 고정합니다. `*-macos.json`은 Swift가, `*-windows.json`은 C#이 쓰고, 상대편이 읽어 같은 값인지 확인합니다. C#은 키 순서(정렬)와 `\n` 줄바꿈까지 Swift와 같게 씁니다. 픽스처 쌍을 비교하면 남는 차이는 `" : "`/`": "` 공백, Swift의 `\/` 이스케이프, 빈 배열의 줄바꿈(`[\n\n]`/`[]`) 세 가지이고, 모두 같은 값으로 읽힙니다.
- 읽기는 Foundation처럼 UTF-8(BOM 유무)과 UTF-16(BOM 유무)을 받습니다. 메모장이나 Windows PowerShell 5.1의 `>`/`Out-File`로 저장한 인벤토리도 가져올 수 있습니다. enum 값은 Swift처럼 정확한 문자열만 받습니다(대소문자 차이, 앞뒤 공백, 쉼표 목록, 숫자는 거부).
- MCP 명령 위험 판정은 `Tests/Fixtures/security/command-risk-macos.json`으로 고정합니다. Swift 분류기가 보안 모드 3 × 접근 수준 4 × 터미널 종류 2 × 브로드캐스트 × 임시 승인 × 명령 7가지, 672개 조합의 판정과 사유를 쓰고, C# 분류기가 같은 결과를 내는지 확인합니다. 사유는 언어와 무관한 이름으로 적습니다.
- 형식을 일부러 바꿀 때는 양쪽에서 `ZD_WRITE_FIXTURES=1`로 테스트를 돌려 픽스처를 다시 쓰고 커밋합니다.

## 3. 구조

```
windows/
  Directory.Build.props        호스트 RID로 빌드, ConptyNativePlatform 설정
  global.json                  .NET 10 SDK, Microsoft.Testing.Platform
  ZDMCPTerm.slnx
  src/ZDMCPTerm.Core/
    Json/                      macOS JSONEncoder/Decoder와 같은 규칙 (SwiftJson), 값으로 비교하는 목록 (ValueList)
    Text/SwiftText.cs          Foundation 문자 집합, 그래핌 단위 길이 (이름 검증을 macOS와 같게)
    Localization/              .strings 파서, printf 형식, L10n
    Models/                    프로필, 그룹, 보안 정책과 위험 패턴(POSIX, PowerShell/cmd), 외관, 분할 레이아웃, MCP 활동 기록
    Storage/                   WorkspaceStore, 내보내기/가져오기, 이름 검증, 원자적 쓰기, 경로 동일성 검사
    Security/                  위험 명령 분류, 승인 대기열(MCP 명령, 특수키), 특수키 저장소(메모리 전용)
    SSH/                       SSH 설정 검증, 명령 생성, 연결 상태 감지
    MCP/                       JSON-RPC 모델, 도구 목록, 라우터, HTTP 서버, 인증 저장소, Focus Context
    Threading/ThreadAffinity.cs  객체가 속한 스레드 (macOS @MainActor 대응, 다른 스레드 호출은 예외)
    State/WorkspaceTabs.cs     그룹별 탭·분할 트리와 선택 (macOS AppCoordinator의 탭 부분, 메모리 전용, 모든 OS)
    State/AppCoordinator.cs    코디네이터: 탭을 세션 관리자·저장소와 잇는 명령과 변경 알림 (UI 스레드에 속함)
    State/AppCoordinator.Broadcast.cs  코디네이터의 그룹 브로드캐스트: 바의 상태, 명령 전송, 실시간 키 미러링 (아래 50)
    State/AppCoordinator.SpecialKeys.cs  코디네이터의 특수키: 툴바·단축키의 입력, 창 열기 요청, 다른 스레드의 변경 넘기기 (아래 51)
    State/MCPCoordinator.cs    코디네이터의 MCP 부분: 라우터, 서버와 토큰, 두 승인 대기열 (UI 스레드에 속함, 아래 48)
    State/SidebarFilter.cs     사이드바 검색 (모든 OS)
    State/SidebarDrop.cs       행에 놓은 위치 → 앞·뒤 (모든 OS)
    State/ProfileDraft.cs      터미널 편집 창의 값과 저장 (macOS ProfileEditorSheet의 상태와 save, 모든 OS)
    State/GroupDraft.cs        그룹 편집 창의 값과 저장 (macOS GroupEditorSheet, 모든 OS)
    Native/GhosttyVt.cs        libghostty-vt P/Invoke (LibraryImport)
    Native/Win32.cs            ConPTY, CreateProcessW, Job Object
    Terminal/TerminalEngine.cs libghostty-vt 터미널 하나 (스레드 안전 래퍼, 키·포커스 인코딩)
    Terminal/KeyInput.cs       플랫폼 중립 키 입력 (키, 수정자, 텍스트)
    Terminal/TerminalRenderState.cs  렌더 상태 → 스냅샷 복사 (바뀐 행만)
    Terminal/TerminalSnapshot.cs     UI 스레드가 읽는 화면 사본 (행별 버전, 커서, 색)
    Terminal/ConPtyProcess.cs  의사 콘솔 안의 프로그램 (macOS CPTYHelper 대응)
    Terminal/LocalTerminalSession.cs  ConPtyProcess ↔ TerminalEngine 연결
    Terminal/WindowsCommandLine.cs    명령줄 인용, 환경 블록
    Terminal/DefaultShell.cs   기본 셸 (PATH의 pwsh.exe, 없으면 Windows PowerShell)
    Terminal/HeadlessSessionManager.cs  창 없는 세션 관리자 (MCP 라우터의 테스트용 세션)
    Terminal/SessionManager.cs          GUI 세션 관리자 (macOS SessionManager, UI 스레드에 속함)
    Terminal/TerminalSessionController.cs  세션 하나: 엔진, 출력 버퍼, 프로그램 수명 (macOS GhosttySessionController에서 뷰를 뺀 것)
    Terminal/ProcessWorkingDirectory.cs 다른 프로세스의 현재 폴더 (PEB에서 읽음, 아래 37)
  src/ZDMCPTerm.Mcp/           zdmcpterm-mcp.exe: stdio 브리지와 `focus-context` (macOS `Sources/zdmcpterm-mcp`)
  src/ZDMCPTerm.App/           WPF 창: 그룹의 탭과 선택된 탭의 분할 창 (UI 6c), MCP 화면 (6d), 사이드바와 편집 창 (6e), 브로드캐스트 바 (6f-1), 특수키 (6f-2)
    MainWindow.cs              코디네이터 변경 → 미룬 조정(뷰는 세션별, 창·분할은 id별로 재사용), 배치 뒤 포커스
    Workspace/TabStrip.cs      탭 바 (상태 점, 제목, 세션 id, 닫기, 끌어서 순서 바꾸기, 메뉴, 이름 바꾸기)
    Workspace/PaneView.cs      분할 창 하나 (머리글, 터미널, 종료·재연결 배너), 상태 색, 창 색
    Workspace/SplitView.cs     분할 하나 (두 칸과 GridSplitter)
    Workspace/Shortcuts.cs     창 단축키 (아래 46, 49, 50, 51)
    Workspace/Sidebar.cs       사이드바 (검색, 그룹 머리글과 터미널 행, 메뉴, 끌어서 옮기기, 아래쪽 버튼과 MCP 상태)
    Workspace/ProfileEditor.cs 터미널 편집 창 (새 터미널, 편집)
    Workspace/GroupEditor.cs   그룹 편집 창 (이름, 아이콘, 색, 기본 MCP 권한)
    Workspace/EditorForm.cs    두 편집 창이 같이 쓰는 칸·단추·배치
    Workspace/GroupIcons.cs    SF Symbols 이름 → Segoe 아이콘 글자
    Workspace/AutomationBorder.cs  UI Automation에 보이는 Border (행과 머리글의 자동화 id)
    Workspace/BroadcastBar.cs  터미널 아래의 브로드캐스트 바(대상 그룹, 칩, 실시간 키, 명령)와 터미널 위의 실시간 키 배너
    Workspace/SpecialKeysBar.cs  툴바 줄의 특수키 버튼 셋(메뉴, 허가 표시)과 특수키 창 버튼(MCP 키 요청 대기 수)
    Workspace/SpecialKeysDialog.cs  특수키 창 (슬롯별 별칭·값·Enter, MCP 키 허가, 지금 입력, 전체 비우기)
    Mcp/McpBar.cs              툴바 줄 오른쪽의 활동 로그 버튼(대기 수)과 서버 상태 버튼
    Mcp/ApprovalOverlay.cs     터미널 위 오른쪽 위의 승인 카드 묶음 (특수키 카드가 위)
    Mcp/ApprovalCards.cs       MCP·특수키 승인 카드 (허용 시간, 남은 시간)
    Mcp/ActivityDrawer.cs      MCP 활동 로그 서랍
    Mcp/McpSettingsDialog.cs   MCP 설정 창 (서버, 토큰, 보안 정책, 클라이언트 설정)
    Mcp/McpLook.cs             MCP 화면의 색, 아이콘, 버튼
    Mcp/TaskbarFlash.cs        작업 표시줄 버튼 깜빡임 (FlashWindowEx)
    Terminal/TerminalView.cs   터미널 표면 (행별 DrawingVisual, 커서·조합 오버레이, IME TextBox)
    Terminal/RowPainter.cs     스냅샷 행 → 배경 + GlyphRun
    Terminal/FontSet.cs        고정폭 글꼴과 글자별 대체 글꼴, 디바이스 픽셀 셀 크기
    Terminal/KeyMapper.cs      WPF 키 → KeyInput (AltGr, 키보드 배열 반영)
    Terminal/RenderStats.cs    프레임 시간 로그
  tests/ZDMCPTerm.Core.Tests/  xunit.v3
  tools/ImeProbe/              WPF 한글 IME 이벤트 기록기 (6절)
  tools/KeyDriver/             실행 중인 앱 창에 SendInput으로 키·마우스 입력(앱 창 위에서만), UI Automation으로 버튼 누르기·값 넣기 (VM 자동 확인용)
  native/                      (git 제외) libghostty-vt 바이너리
  vm.local.env                 (git 제외) VM 접속 정보
```

## 4. 빌드와 테스트

- Mac: `cd windows && dotnet test ZDMCPTerm.slnx` — 엔진·명령줄 테스트를 실행하고 Windows 전용 테스트는 건너뜁니다.
- Windows VM: `scripts/windows-vm.sh test` — `windows/`를 VM으로 보내 빌드하고 전체 테스트를 실행합니다. `-showLiveOutput`을 덧붙이면 테스트 로그(ConPTY 원시 출력 등)가 보입니다.
  - 관리자 계정의 SSH 세션은 관리자 권한(High)으로 돌므로, 권한이 필요한 동작(심볼릭 링크 만들기 등)도 성공합니다. 앱처럼 일반 권한(Medium)에서 확인하려면 `scripts/windows-vm.sh test-desktop`을 씁니다. 로그인된 데스크톱 세션에서 예약 작업으로 테스트를 실행하고 로그 끝에 권한 수준을 적습니다. 권한에 따라 결과가 갈릴 수 있는 변경은 둘 다 실행합니다.
- 공용 파일: VM 동기화는 `windows/`와 함께 `Sources/ZDMCPTermCore/Resources`(문자열 표)와 `Tests/Fixtures`(JSON 픽스처, 위험 판정표)도 보냅니다. Swift 쪽 픽스처 테스트는 `swift test --filter CrossPlatformFixtureTests`입니다.
- VM 접속 정보는 환경 변수 `ZD_WIN_VM`(`user@host`) 또는 `windows/vm.local.env`로 줍니다. 공개 저장소로 나가므로 스크립트에 주소를 적지 않습니다.
- GUI 확인용 명령:
  - `launch <exe> [args]`: 예약 작업으로 로그인된 데스크톱 세션에서 실행합니다(SSH 세션에서는 창이 보이지 않음).
  - `drive <steps...>`: `tools/KeyDriver`로 앱 창에 키를 보냅니다. 예: `drive hangul:on keys:gksrmf hangul:off text:dir key:Enter chord:Ctrl+C size:1000x700`. 키마다 앱이 포그라운드인지 확인하고, 아니면 멈춥니다. `size:`는 앱 창의 크기만 바꿉니다. `invoke:<자동화 id>`는 포커스를 받지 않는 버튼(승인 카드, MCP 버튼, MCP 설정 창)을 UI Automation으로 누릅니다. 같은 방식의 단계: `set:<id>=<값>`(입력란), `focus:`, `select:`(목록 항목), `expand:`·`collapse:`(하위 메뉴), `toggle:<id>[=on|off]`. 이 단계들은 입력을 보내지 않으므로 포그라운드가 필요 없고, 키·마우스 단계가 없는 실행은 포그라운드를 건드리지 않습니다. 마우스 단계 `click:<id>`, `rclick:<id>`(메뉴 열기), `drag:<id>><id>[@비율]`(요소 가운데에서 다른 요소의 높이 비율 지점으로 끌기)는 SendInput으로 보내되, 이벤트마다 포그라운드 창과 그 지점 아래의 창이 모두 앱 프로세스의 것일 때만 보내고 아니면 멈춥니다. 누를 지점은 요소의 가운데이며, 그 지점에서 UI Automation이 찾은 요소가 그 요소(또는 그 안)가 아니면, 즉 잘리거나 가려졌으면 누르지 않고 멈춥니다. 끌기 도중에 멈추면 버튼을 놓는 이벤트도 보내지 않으므로(다른 창으로 가게 되므로) 마우스 버튼이 눌린 채 남을 수 있습니다. 그때는 VM에서 마우스를 한 번 누르면 풀립니다. 자동화 id에는 공백을 쓰지 않습니다(단계를 공백으로 나눔).
  - `scripts/windows-ui-check.sh [--no-build] [--shots <폴더>]`: 위 명령으로 창의 키 경로를 차례로 확인합니다(8절 UI 포팅 진행).
  - `guest-screenshot <png>`: VM 안에서 화면을 캡처해 가져옵니다. 창이 없는 `conhost --headless`로 실행해 앱의 포그라운드를 뺏지 않습니다. Mac 쪽 `screenshot`은 VMware 창이 가려져 있으면 갱신이 멈춘 화면을 줍니다.
  - `build`/`test`는 빌드 전에 이 빌드 디렉터리에서 실행된 앱을 종료합니다(실행 중인 앱이 `OpenConsole.exe`를 잠가 빌드가 실패하므로).
- 앱 옵션: `zdmcpterm.exe --store <workspace.json 경로>`(작업 공간 파일, 기본은 `%LOCALAPPDATA%\zdmcpterm\workspace.json`; 시험 실행은 새 파일로), `--trace`(키·IME 이벤트 기록), `--trace-ui`(변경마다 탭·분할 트리, 포커스 세션, 격자 크기, 세션 제목과 상태, 탭 바의 제목, 사이드바(검색어, 그룹과 행, 선택·포커스·접힘·MCP 권한 표시), 단축키, 알림, MCP 서버 상태, 승인 카드, 활동 로그·설정·편집 창 열고 닫기, 사이드바 보이기·숨기기 기록 — `scripts/windows-ui-check.sh`가 이것으로 판정), `--mcp-port <포트>`(저장된 포트 대신 이 포트에서 MCP 서버를 엶. 저장 값은 그대로), `--shell <프로그램>`·`--startup "<명령>"`(작업 공간의 첫 터미널 대신 이 셸·시작 명령으로 `spike` 로컬 터미널을 작업 공간에 만들어 엶 — 작업 공간에 남으므로 `--store`와 같이 씀), `--size 1600x1000`, `--font-size 14`, `--exit-on-end`(첫 터미널의 프로그램이 끝나면 창을 닫음), `--headless 164x47 --command "<명령줄>"`(창 없이 명령 실행, 비교 기준), `--text-rendering grayscale|cleartype|aliased|auto`, `--text-hinting auto|fixed|animated`. 창은 6a 단계부터 `SessionManager`의 프로필 세션으로 돌므로 `--command` 대신 `--shell`/`--startup`을 받습니다. 7절의 측정은 그 전에 `--command`로 했습니다. 로그는 `%LOCALAPPDATA%\zdmcpterm-spike\render.log`이며, 종료할 때 프레임 시간과 프로세스·스레드별 CPU 시간을 남깁니다.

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

1. ConPTY 읽기 스레드가 출력을 엔진에 넣고 프레임을 요청합니다. 요청은 플래그 하나로 합쳐지고, UI 스레드에서 `CompositionTarget.Rendering`에 한 번 연결됩니다. 프레임 사이 간격은 최소 1/60초입니다(아래 측정 참고).
2. `Rendering`에서 `TerminalRenderState.Capture`가 바뀐 행만 스냅샷에 복사합니다.
3. 행마다 `DrawingVisual` 하나를 두고, 버전이 바뀐 행만 다시 그립니다. 배경은 같은 색끼리 합치고, 글자는 글꼴·색이 같은 구간마다 `GlyphRun` 하나로 그립니다.
4. 커서와 IME 조합 글자는 별도 오버레이 비주얼에 그립니다. 커서가 깜빡여도 행은 다시 그리지 않습니다.

VM에서 확인한 것(KeyDriver 합성 입력과 VM 안 캡처):

- PowerShell 프롬프트, PSReadLine 색, 블록 커서, 키 입력과 명령 실행.
- 한글 출력: Cascadia Mono에 없는 글자는 맑은 고딕으로 대체되고 두 칸 폭으로 그려집니다.
- 한글 입력: "한글 입력"이 정상 확정되고, 조합 중인 글자가 커서 위치에 밑줄과 함께 그려집니다.
- 조합 중 Ctrl+C, Enter, Esc(PowerShell에서 "한그" 조합 중에 누름): 확정 글자 '그'를 먼저 보내고, 그다음 키(`\x03`, `\r`, `\x1b`)를 보냅니다. 화면에 "한그^C"가 찍히고, Enter는 "한그" 명령을 실행하고, Esc는 줄을 비웠습니다.
- 조합 취소(ㄱ → 그 → Backspace 두 번): 빈 문자열 확정이 오면 아무것도 보내지 않고, 조합 표시를 지웁니다. 화면에 남는 글자가 없습니다.

### 겪은 함정: 커서는 dirty 상태에 들어가지 않음

`libghostty-vt` 렌더 상태의 dirty 플래그는 행 내용만 반영합니다. 커서만 움직이거나 숨김/표시만 바뀌면 dirty가 아니어서, 처음 구현은 이전 커서를 계속 그렸습니다.

PSReadLine은 키마다 `?25l` → 글자 → 커서 이동 → `?25h`로 화면을 고칩니다. 프레임이 그 사이에 걸리면 커서가 숨은 상태로 남았고, IME 조합 글자는 확정된 글자 위(이전 커서 위치)에 그려졌습니다.

이제 `Capture`는 매번 커서를 읽고, 커서만 바뀌어도 스냅샷 버전을 올립니다(`FollowsTheCursorWhenNoRowChanges`).

### 렌더링 측정

환경: 위 VM(4 vCPU), Release 빌드, WPF render tier 2(하드웨어), Cascadia Mono 14 DIP(셀 8.00x16.67 DIP). 창은 VM 화면(1967x1219 px)을 거의 채웁니다(약 2.3 Mpx). 작업은 22.9 MB 색 텍스트 파일 `type`(150,000줄, 줄마다 전경·배경색)입니다.

무엇을 재는지:

- 실행 시간(창 / `--headless`): ConPTY 읽기 스레드는 그리기를 기다리지 않으므로, 이 값으로는 렌더러 비용을 알 수 없습니다. 화면이 프로그램을 늦추지 않는다는 것만 보여 줍니다.
- 프로세스 CPU와 스레드별 CPU: WPF 렌더 스레드(글자 래스터화)까지 포함한 렌더러 비용입니다. headless의 CPU(약 1.5 s)는 읽기 스레드와 엔진 처리입니다.
- UI 스레드 ms/frame: 스냅샷 캡처와 행 그리기 기록 시간입니다.

| 구성 | 격자 | 프레임/s | 실행 (창 / headless) | 프로세스 CPU (창 / headless) | 렌더 스레드 CPU | UI ms/frame 평균 / p95 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 1. 프레임 제한 없음, ClearType | 164x47 | 762 | 14.6 / 13.85 s | 26.48 / 1.56 s | 약 13 s (추정) | 1.09 / 1.71 |
| 2. 60 Hz 제한, ClearType | 164x47 | 33 | 14.6 / 14.69 s | 8.81 / 1.39 s | 5.38 s (프레임당 11 ms) | 1.42 / 3.23 |
| 3. 60 Hz 제한, Grayscale (현재 기본값) | 164x47 | 34 | 13.5 / 14.53 s | 5.28 / 1.52 s | 2.62 s (프레임당 5.8 ms) | 1.35 / 3.56 |
| 4. 3과 같고 글꼴 7 DIP | 328x91 | 34 | 13.5 / 14.54 s | 5.58 / 1.50 s | 2.02 s | 2.98 / 6.91 |

1의 렌더 스레드 값은 스레드별 기록을 넣기 전이라, 프로세스 CPU에서 UI 스레드(11,131프레임 × 1.09 ms)와 읽기 스레드(약 1.5 s)를 뺀 추정입니다. 2~4는 종료할 때 살아 있는 스레드 중 CPU를 가장 많이 쓴 스레드입니다. 이 스레드는 UI 스레드가 아니고, 프레임 수에 비례합니다.

알게 된 것:

- **프레임 제한이 필요했습니다.** 이 VM에서는 출력 중 `CompositionTarget.Rendering`이 초당 760회쯤 불렸고, 매번 그리느라 프로세스가 1.8코어를 썼습니다. 이제 마지막 프레임 뒤 1/60초가 지나지 않았으면 `DispatcherTimer`로 미룹니다. 타이머 해상도(약 15.6 ms) 때문에 출력 폭주 중에는 초당 약 34프레임이 됩니다. 타이핑처럼 프레임이 드물 때는 바로 그립니다.
- **비용은 WPF 렌더 스레드에 있습니다.** WPF는 바뀐 `GlyphRun`마다 글자를 다시 래스터화합니다. 출력 폭주에서는 매 프레임 모든 행이 바뀌므로, 전체 화면 한 번에 ClearType은 약 11 ms, Grayscale은 약 5.8 ms가 듭니다. 같은 조건에서 한 번씩 비교했을 때 렌더 스레드 CPU는 ClearType 5.4~6.3 s, Grayscale 2.6~2.8 s, Aliased 5.1 s, ClearType + `TextHintingMode.Animated` 5.2 s였습니다. 그래서 기본값을 Windows Terminal과 같은 Grayscale로 두었습니다(`--text-rendering`으로 바꿀 수 있음).
- **렌더 스레드 비용은 셀 수가 아니라 픽셀 면적을 따라갑니다.** 4는 셀이 3.9배지만 창 면적이 같고, 렌더 스레드 CPU도 비슷했습니다. 셀 수에 비례하는 UI 스레드 시간은 2.2배였습니다.
- **실행 시간 차이는 한 번씩 잰 값의 잡음 범위 안입니다.** 창이 더 빠른 경우와 느린 경우가 섞여 있습니다. 처리량(약 1.6 MB/s)은 ConPTY와 엔진 처리 쪽이 정합니다.
- **화면이 따라옵니다.** 출력 중 약 5초 간격으로 찍은 두 캡처의 맨 앞 줄 번호가 84619 → 128109로 바뀌었고, 글자도 깨끗하게 읽혔습니다.
- **출력 폭주 중 Ctrl+C가 빠르게 듣습니다.** Ctrl+C를 보낸 뒤 `type`이 끝나기까지 29 ms, 33 ms였습니다(2회. KeyDriver 기록 시각부터 앱의 종료 기록까지).
- 최대 프레임 시간(8~77 ms)은 첫 프레임만이 아니라 14번째, 43번째, 256번째 프레임 등에서도 나왔습니다. 원인(GC, JIT 단계 전환 등)은 조사하지 않았습니다.
- 초기 구성(1)으로 잰 다른 작업: `dir /s C:\Windows\System32`, 21.2 MB 일반 텍스트, 대체 화면 전체 다시 쓰기 300회. UI 스레드는 프레임당 평균 1.1~4.9 ms였습니다. 앞의 두 작업은 실행 시간이 headless와 잡음 범위 안이었습니다. 대체 화면 작업(0.7 s / 0.52 s)은 실행 시간 대부분이 PowerShell 시작이라 비교에 쓰지 않았습니다.

결론(잠정): 지금은 WPF retained-mode(`GlyphRun` + 행별 `DrawingVisual`)를 유지합니다. 다만 비용이 픽셀 면적에 비례하므로, 4K 전체 화면(약 8.3 Mpx)에서는 이 VM 기준으로 전체 다시 그리기 한 번에 렌더 스레드가 약 20 ms를 쓸 것으로 추정됩니다. 실제 하드웨어의 4K 전체 화면에서 측정해, 출력 폭주 중 초당 약 30프레임을 유지하지 못하면 글리프 아틀라스 렌더러(`WriteableBitmap` 또는 `D3DImage` + D3D11)로 바꿉니다. 스냅샷 → 그리기 경계가 분리되어 있어 바꿀 범위는 `RowPainter`와 `TerminalView`의 행 비주얼입니다.

### 남은 수동 확인

합성 입력으로는 실제 키보드 타이밍과 IME 전환을 완전히 재현할 수 없습니다. 실제 키보드로 다음을 확인해야 합니다.

- 한글 직후 Ctrl+C
- vim에서 조합 중 Esc
- 빠른 연속 입력
- 한/영 전환 직후 단축키
- 프로그램이 끝난 세션과 다시 시작한 세션에서 휠로 스크롤백 넘기기(40, 41). `KeyDriver`는 휠을 보내지 않고, 마우스 입력은 포인터 아래 창으로 가므로 자동으로 확인하지 않습니다.

확인 방법: `zdmcpterm.exe --trace`로 실행하고 `render.log`의 `[input]` 줄을 봅니다.

## 8. Core 포팅 진행

macOS 테스트를 수용 기준으로 삼아 단계별로 옮깁니다. 단계마다 Mac과 VM에서 테스트가 통과한 상태로 커밋합니다. 테스트 이름은 Swift와 1:1로 맞춥니다.

| 단계 | 범위 | 상태 |
| :--- | :--- | :--- |
| 1 | 공용 JSON 픽스처 (Swift 쪽 고정) | 완료 |
| 2 | L10n, 모델, 이름 검증, 원자적 쓰기, `WorkspaceStore`, 내보내기/가져오기 | 완료 |
| 3 | 보안: 위험 명령 분류, 승인 관리자, 특수키 저장소 | 완료 |
| 4 | 터미널 보조 기능, SSH 설정 파서/명령 생성/감지 | 완료 |
| 5 | MCP 모델, 인증, 레지스트리, 라우터, HTTP 서버, 통합 테스트, Focus Context | 완료: 와이어 형식, 도구 목록, 라우터(macOS 응답 57개로 고정), 창 없는 세션 관리자, HTTP 서버와 인증(macOS 응답 136개로 고정), Focus Context(macOS 결과 92개로 고정), stdio 브리지(`zdmcpterm-mcp.exe`) |

### UI 포팅 진행

macOS 앱 계층(`Sources/ZDMCPTermApp`)을 WPF로 옮깁니다. 단계마다 Mac과 VM에서 테스트가 통과하고 VM의 창에서 확인한 상태로 커밋합니다.

| 단계 | 범위 | 상태 |
| :--- | :--- | :--- |
| 6a | GUI 세션 관리자: `SessionManager`(`ITerminalSessionManager`)와 `TerminalSessionController`. 세션 수명, 재연결과 자동 재연결, 엔진에서 화면 읽기, 승인 대기 표시, 포커스와 작업 폴더, UI 스레드 소속(44). 스파이크 창과 `TerminalView`가 이것으로 돎 | 완료 |
| 6b | 코디네이터 모델: 그룹별 탭과 분할 트리(`WorkspaceTabs`, 메모리 전용 — macOS도 탭을 저장하지 않음), 선택과 포커스 세션, 세션 관리자 콜백(`OpenTabRequested`·`CloseSessionRequested`·`SessionFocused`, `FocusedSessionProvider`)과 가져오기 반영, 열기·분할·닫기·재연결·그룹 이동 명령(`AppCoordinator`, 45) | 완료 |
| 6c | 창·탭·분할 창 UI: 탭 바, 분할 창 머리글과 배너, 분할선, 단축키(46). 코디네이터의 `Changed`는 조정을 예약만 하고, 조정은 세션별 `TerminalView`와 id별 창·분할을 재사용함. 선택된 탭만 배치(macOS와 같음) | 완료 |
| 6d | MCP 서버 연결과 승인 다이얼로그: `MCPCoordinator`(서버·토큰·두 승인 대기열, 다른 스레드의 이벤트를 UI 스레드로), 탭 바 오른쪽의 활동 로그 버튼(대기 수)과 서버 상태 버튼, 터미널 위의 승인 카드(MCP·특수키), 활동 로그 서랍, MCP 설정 창, 작업 표시줄 깜빡임(48) | 완료 |
| 6e | 사이드바(검색, 그룹 머리글과 터미널 행, 메뉴, 끌어서 옮기기, 새 터미널·그룹 버튼, MCP 상태), 터미널·그룹 편집 창, 단축키(49). 편집 창의 값과 저장은 Core의 `ProfileDraft`·`GroupDraft`(모든 OS에서 테스트) | 완료 |
| 6f-1 | 그룹 브로드캐스트: 코디네이터의 바 상태·명령 전송·실시간 키 미러링(`AppCoordinator.Broadcast.cs`), 터미널 아래의 바와 위의 배너, 탭 바의 버튼, 그룹 머리글 버튼과 메뉴, Ctrl+Alt+Shift+B(50) | 완료 |
| 6f-2 | 특수키: 코디네이터의 입력·창 요청(`AppCoordinator.SpecialKeys.cs`), 툴바 줄(탭 바 위로 나눔)의 슬롯 버튼과 메뉴, 특수키 창, Ctrl+Alt+Shift+1~3·K(51) | 완료 |
| 6f-3 | 테마와 글꼴: macOS 테마 목록(485개)과 적용(`TerminalEngine.SetTheme`), 코디네이터의 모양 명령(`AppCoordinator.Appearance.cs`), 모양 창, Ctrl+Shift+=·-, Ctrl+Alt+Shift+0·T(52) | 완료 |
| 6f-4 | 백업 | 예정 |

VM 창에서 확인한 것(6a): cmd에서 `exit 3` → 종료 안내가 화면에 나오고 창 제목에 `[exited 3]`, Ctrl+Shift+R → 새 cmd가 빈 화면에서 시작하고 제목이 돌아옴, 그 뒤 한글 IME 입력(`echo after-restart 한글`), 창을 닫으면 셸 프로세스가 남지 않음, `--shell cmd.exe --startup exit --exit-on-end` → 시작 명령이 입력되고 종료 코드 0으로 창이 닫힘.

6b는 창 없는 모델 단계라 VM 창 확인이 없습니다. 코디네이터를 창에 붙이는 것은 6c입니다.

VM 창에서 확인한 것(6c, 새 작업 공간 `--store`, `--shell cmd.exe --trace-ui`, KeyDriver로 입력하고 로그로 판정): 탭마다·창마다 다른 표식(`title MARKA` 등, PowerShell은 `cmd /c title …`)이 ConPTY의 제목으로 그 세션에만 도착함. 새 로컬 탭(Ctrl+Shift+T), 다음 탭(Ctrl+Tab), 오른쪽 분할(Ctrl+Shift+D, 117×29 → 58×29 둘), 이전 창(Ctrl+Shift+[), 창 닫기(Ctrl+Shift+W) 뒤 클릭 없이 남은 창으로 입력, 아래 분할(Ctrl+Alt+Shift+D, 117×13 둘), 탭 번호(Ctrl+Alt+2), 마지막 창인 탭 닫기 뒤 남은 탭의 포커스 창으로 입력, 한글 조합 중(`하`) 다음 창(Ctrl+Shift+]) → 조합된 글자는 원래 창에 확정되고 새 창에는 들어가지 않음, Alt+F4로 닫으면 앱·OpenConsole·셸이 남지 않음, `--startup exit --exit-on-end` → 종료 0 뒤 창이 닫힘. 마우스로만 하는 것(탭 클릭·끌기·메뉴·이름 바꾸기, 머리글·배너 버튼, 분할선 끌기, 알림 창)은 수동 확인 항목입니다.

창 점검 스크립트: 위 확인은 `scripts/windows-ui-check.sh`로 옮겨 6d 이후 단계마다 다시 돌립니다. 실행마다 VM의 `C:\dev\zdmcpterm-ui\check-<시각>`에 새 작업 공간과 로그를 만들고, 키는 KeyDriver로 보내고, 판정은 `--trace-ui` 로그로 합니다(항목마다 `ok`/`FAIL`, 하나라도 실패하면 종료 코드 1). 6c 뒤에 더한 항목: 이전 탭(Ctrl+Shift+Tab), 한글 모드에서 글자 단축키(Ctrl+Shift+T·D), PowerShell `exit 3` → 상태 `disconnected 3`과 배너(스크린숏) → Ctrl+Shift+R → 같은 세션에 표식, 화면 지우기(Ctrl+Shift+K) 뒤 명령과 창 크기 변경(KeyDriver `size:` 단계, 스크린숏; PowerShell은 지운 내용이 돌아오지 않음, cmd는 아래 47), `--shell nosuch.exe` → 창은 떠 있고 `[ui] alert:` 로그(6a의 종료 코드 1을 대신함), `--exit-on-end`. 2026-12-08 실행: 37개 항목 모두 통과. 6f-1부터는 `--only main,sidebar,broadcast,nosuch,exit-on-end,mcp,special-keys`(special-keys는 6f-2부터) 중 일부 섹션만 돌릴 수 있습니다. 모르는 섹션 이름이면 종료 코드 2로 끝나고, 점검이 하나도 돌지 않으면 실패로 칩니다.

VM 창에서 확인한 것(6d, 같은 스크립트, `--mcp-port 24611`; 클라이언트는 VM 안의 PowerShell이 작업 공간 옆 토큰으로 보내고, 카드와 버튼은 KeyDriver `invoke:`로 누름): 지정한 포트에서 서버 실행, MCP 바 버튼으로 설정 창 열기 → 멈춤 → 시작 → 완료, 스마트 모드의 위험 명령(`rd /s /q …`) `run_command` → 카드와 세션의 승인 대기 상태 → 거절(클라이언트가 `USER_REJECTED`를 받음) → 같은 요청을 1회 허용(명령 실행, 세션 상태 복귀), 사전 승인 카드가 떠 있는 동안 친 키가 터미널로 가고 포커스가 그대로임(스크린숏) → 60분을 골라 허용(`granted_minutes` 60), 활동 로그 서랍을 버튼과 Ctrl+Alt+Shift+M으로 열고 닫기(스크린숏), Ctrl+Alt+Shift+,로 설정 창 → 임시 허가 취소 → 같은 사전 승인 요청에 다시 카드 → 카드가 떠 있는 채 Alt+F4 → 창이 닫히기 전에 답을 내보냄(`[ui] mcp clients answered in … ms`) → 클라이언트가 종료 사유를 받음 → 앱·OpenConsole·셸이 남지 않음, 새 실행에서 20초 뒤에 시작하는 `reconnect_terminal`(`force`)이 진행 중인 채 Alt+F4 → 2초 기다린 뒤 닫힘(`[ui] mcp clients cut after 2 s`), 클라이언트 연결이 끊기고 프로세스가 남지 않음. 2026-12-08 실행: 6c 항목을 합쳐 69개 모두 통과.

VM 창에서 확인한 것(6e, 같은 스크립트; 메뉴와 끌기는 KeyDriver의 마우스 단계, 편집 창은 UI Automation 단계로): 6c에서 수동이던 탭 메뉴로 이름 바꾸기와 탭 끌기(선택되지 않은 탭을 맨 앞으로). 사이드바용 새 실행에서 시작 상태, Ctrl+Alt+Shift+G로 새 그룹 → 이름·네 번째 아이콘·세 번째 색(작업 공간 파일에 `terminal.fill`·`#F59E0B`) → 머리글 클릭으로 그룹 선택 → 머리글의 `+`로 새 터미널(cmd.exe) → 저장하면 그 그룹에 탭이 열리고 키가 그 세션에만 감 → 행 메뉴의 편집으로 이름 바꾸기 → 편집 창이 닫힌 뒤 키가 터미널로 감 → 행 메뉴의 MCP 권한(읽기 전용 표시), 그룹 메뉴의 기본 MCP 권한(항상 묻기 표시), 행 메뉴의 그룹 이동(탭이 따라가고 선택된 그룹은 그대로) → 행을 다른 행의 위쪽에, 행을 그룹 머리글에, 머리글을 다른 머리글에 끌어 놓기 → 펼침 버튼으로 접고 펴기 → 검색 입력란에 `web`과 한글 조합 `글` → 걸러진 목록, 입력란에서 Ctrl+Alt+Shift+S 두 번(숨김·보임) 뒤 키가 터미널로 가고 친 글자가 터미널에 들어가지 않음(표식이 그대로 제목이 됨) → 그룹 삭제(터미널은 다른 그룹으로) → 그룹 메뉴의 모두 닫기 → 빈 화면의 모두 열기 → 행 클릭으로 그 터미널에 포커스 → Ctrl+Shift+N 뒤 취소 → Ctrl+Alt+Shift+Up·Down으로 그룹 순서 → 행을 다른 행의 아래쪽에 놓기 → 탭 바의 `+`로 SSH 터미널(호스트·사용자·포트, 저장 뒤 열지 않음; 작업 공간 파일에 `ssh`·호스트·`2222`·사용자, 탭이 열리지 않음) → 이미 있는 그룹 이름은 저장되지 않고 창이 열린 채 남다가 취소로 닫힘 → 그룹 메뉴의 편집으로 이름 바꾸기 → 탭이 열린 터미널을 행 메뉴로 삭제 → 키가 포커스 세션에만 감 → Alt+F4 뒤 프로세스가 남지 않음. 편집 창 두 개와 사이드바는 스크린숏으로 봤습니다. 2026-12-08 실행: 6c·6d 항목을 합쳐 117개 모두 통과. 점검에서 찾아 고친 것: 머리글을 빠르게 끌면 끌기가 시작되지 않음(49), 그룹 편집 창의 아이콘·색과 터미널 편집 창의 체크박스가 UI Automation의 토글에 반응하지 않음(클릭 이벤트만 받았음. 이제 `Checked`·`Unchecked`).

VM 창에서 확인한 것(6f-1, 같은 스크립트의 `broadcast` 섹션, 새 실행; 세션은 cmd `title` 표식이 어느 세션의 제목이 됐는지로 판정): Ctrl+Alt+Shift+B로 바 보이기 → 탭 바의 버튼으로 숨기기, Local 그룹에 `web`(분할해 세션 둘)과 `db`, SSH 그룹에 `other`(로컬로 골라 만듦) → Local 그룹 메뉴의 브로드캐스트… → `db` 칩으로 빼기 → 보내기 버튼과 Enter로 보낸 명령이 spike와 web의 세션 둘에만 감(`db`·`other`에는 가지 않음. 횟수는 Core의 `GroupBroadcastTests`가 셈) → 실시간 키를 켜고 web의 한 세션에서 친 키가 spike와 web의 다른 세션으로 감(친 세션에는 한 번만) → 빠진 `db`와 다른 그룹의 `other`에서 친 키는 그 세션에만 → 배너의 멈춤 뒤 spike에서 친 키는 spike에만 → 바 닫기 → Alt+F4 뒤 프로세스가 남지 않음. 바와 배너는 스크린숏으로 봤습니다. 2026-12-08 실행: 이전 항목을 합쳐 142개 모두 통과(이 섹션 25개). 점검에서 찾은 것: 이름에 ssh가 들어간 그룹에서 만든 새 터미널은 SSH 종류로 시작합니다(macOS 편집 창과 같은 `ProfileDraft` 동작이라 스크립트가 로컬을 고릅니다).

VM 창에서 확인한 것(6f-2, 같은 스크립트의 `special-keys` 섹션, 새 실행, `--mcp-port`; 키는 값 `title MKSK…`가 어느 세션의 제목이 됐는지로 판정): 비어 있는 슬롯의 Ctrl+Alt+Shift+1 → 슬롯 1을 앞에 둔 창(스크린숏) → 별칭·값·Enter 자동 전송을 넣고 저장 → 분할해 세션 둘에 실시간 키를 켠 채 툴바의 슬롯 1 버튼 → 값이 포커스 세션에만 감 → 바 닫기 → 툴바의 창 버튼 → 슬롯 2 저장 → Ctrl+Alt+Shift+2 → 다음 표식이 포커스 세션에 감(키가 터미널로 돌아옴) → MCP `send_special_key`에 카드와 툴바의 대기 수 1 → 1회 허용 → 그 세션에 입력 → 창에서 10분 허가 뒤 취소(허가는 남음) → 카드 없이 입력 → 메뉴의 허가 취소 → 다시 카드 → 거절 → `request_special_key_approval` 카드에서 30분 → 툴바의 허가 표시(스크린숏) → Ctrl+Alt+Shift+K → 보기로 값을 보인 채(스크린숏) 손대지 않고 저장 → 허가가 남고 Ctrl+Alt+Shift+1이 그대로 입력됨 → 누출 검사(51) → 메뉴로 슬롯 2 지우기 → 세션에서 `exit` 뒤 "현재 터미널에 입력" → 특수키 창 위의 알림(스크린숏) → 확인 → 전체 비우기 → Alt+F4 뒤 프로세스가 남지 않음. `broadcast` 섹션에는 실시간 키를 켠 채 web의 한 세션에서 한글 IME로 확정한 글자(`한`)가 spike와 web의 다른 세션에도 가는 항목을 더했습니다(제목 `MKBH한`). 2026-12-08 실행: 이전 항목을 합쳐 191개 모두 통과(special-keys 섹션 48개, broadcast 섹션 26개). 점검에서 찾아 고친 것: 툴바 버튼의 메뉴가 열리지 않음(`ContextMenuOpening`에서 메뉴를 처음 만들면 WPF가 열지 않습니다. 사이드바처럼 미리 만든 메뉴를 열 때 채웁니다), KeyDriver의 대상 창(51), 탭 바 오른쪽에 특수키를 더하자 main 섹션의 탭 끌기에서 셋째 탭이 잘려 끌 수 없음(툴바 줄을 나눈 까닭, 51).

VM 창에서 확인한 것(6f-2 뒤 좁은 창, 같은 스크립트): main 섹션에서 가장 작은 창(1440×930 px, 960×620 DIP)에 탭 여섯 → 새로 연 탭 6이 보이고 클릭됨 → Ctrl+Alt+1 뒤 탭 6이 가려짐(KeyDriver가 누르지 않음) → 탭 위에서 휠(KeyDriver `wheel:`) → 선택된 탭의 제목이 바뀐 뒤에도 탭 6이 보이고 클릭으로 골라짐. 고치기 전 앱(탭 바에 자동화 id만 더함)에서는 이 중 세 항목이 실패했습니다(새 탭 6이 가려짐, 휠 뒤에도 가려짐, 그래서 고르지 못함). special-keys 섹션에서 8자 별칭 셋(`MMMMMMMM` 등), 허가, 기다리는 키 요청을 둔 채 1650×1000에서는 별칭이 그대로 보임 → 가장 작은 창에서 사이드바를 가장 넓게 끌면 별칭 대신 `K1`~`K3` → 슬롯 3의 메뉴(편집…)와 특수키 창 버튼을 마우스로 누름 → 요청 거절. 별칭을 줄이기 전에는 슬롯 3의 별칭이 잘리고 특수키 창 버튼과 대기 수가 가려져 그 버튼을 누르지 못했습니다(스크린숏). 화면 지우기 뒤 창 크기 변경은 최소 크기보다 큰 1600×1000, 1500×950으로 바꿨습니다. 2026-12-08 실행: 205개 모두 통과. 점검에서 찾아 고친 것: 별칭을 줄이는 첫 구현은 측정할 때마다 라벨을 별칭으로 되돌렸다가 다시 줄였는데, 바뀐 라벨이 다음 배치에서 바를 다시 측정하게 해 배치가 끝나지 않았습니다(창이 멈추고 UI Automation이 시간 초과). 이제 답이 바뀔 때만 라벨을 바꿉니다.

### 테스트 대응표

| Swift 스위트 | Swift | C# | 비고 |
| :--- | ---: | ---: | :--- |
| CrossPlatformFixtureTests | 9 | 9 | C#은 macOS 파일 읽기, Windows 파일 고정, 위험 판정표 672행 재현. 추가 14건: 키 순서, 출력 형식, 입력 인코딩, 소문자 UUID, Swift가 거부하는 값 10종 |
| WorkspaceStoreTests | 8 | 8 | `mcpExportAndImportTools…`는 프로그램을 실행하지 않으므로 메모리 속 세션(`EchoSessionManager`)으로 돌림. 추가 7건: 아래 차이점 1·2·5, BOM이 있는 파일 |
| SplitLayoutTests | 1 | 1 | 추가 1건: 이웃 이동, 탭의 세션 대체 |
| LocalizationTests | 3 | 3 | 추가 2건: `.strings` 이스케이프, 모든 형식 지정자 처리 |
| (Windows 전용) WindowsPathRulesTests | – | 5 + 24 | 사실 5건과 이론 행 24개: 보호 경로 표기, 하드/심볼릭 링크, 스냅샷 이름 규칙 |
| SecurityPolicyTests | 6 | 6 | 추가 5건: 승인과 시간 초과가 겹쳐도 한 번만 결정, 이벤트 처리기 안에서 바로 응답, 시간 초과 뒤 응답 무시, 임시 승인 만료, 활동 기록 300개 |
| SpecialKeyTests | 4 | 4 | 라우터를 거치는 2건은 Windows에서 실제 cmd.exe(macOS는 `/bin/sh`)로, 다른 OS에서는 입력을 되돌려 주는 메모리 속 세션으로 돌림. 추가 4건: `ToString`에 값 없음, 긴 비밀값부터 가리기, 슬롯 범위와 1회 허가 소모, 남은 시간 표시 |
| (Windows 전용) WindowsCommandRiskTests | – | 7 + 110 | 사실 7건과 이론 행 110개: PowerShell/cmd 위험 명령 63(줄 이음 5, 따옴표 안 구분자 5 포함), 평범한 명령 33, POSIX와 중복 없음 7(`-Rf`, `-fR`, `\` 줄 이음 포함), 줄바꿈 뒤 `sudo` 3, `\r` 줄바꿈 4, 검사하지 못한 패턴 3, 줄 이음과 차단 패턴, 빈 패턴, 패턴 컴파일, macOS 픽스처 패턴 |
| TerminalTextFixtureTests | 1 | 5 | Swift가 입력 97개에 대한 macOS 출력을 `Tests/Fixtures/terminal/text-macos.json`에 고정하고 C#이 재현: 이스케이프 제거 31(깨진 시퀀스, 백스페이스와 결합 문자), 출력 바이트 조각 11(조각 사이에서 잘린 UTF-8), SSH 설정 14(Foundation 줄바꿈, 정준 등가 별칭, Swift 정수 해석), 연결 상태 감지 18, 세션 제목 23 |
| SSHConfigParserTests | 5 | 5 | 추가 2건: BOM·잘못된 UTF-8·폴더·없는 파일 읽기, Windows 경로 `Include`(Windows 전용) |
| SessionTitleTests | 3 | 3 | |
| OutputRingBufferTests | 2 | 2 | 추가 4건: 받은 바이트 복사, 버퍼보다 큰 조각, `Clear` 뒤 순번과 시각, 마지막 줄 |
| PastedImageStagingTests | 6 | 6 | 비공개 확인은 Windows에서 ACL(사용자, SYSTEM, Administrators만)로 합니다. 추가 4건: 기본 위치, 숨김 파일 유지, 다른 프로그램이 연 파일 건너뜀(Windows 전용), 링크는 링크만 지움 |
| (Windows 전용) LaunchSpecTests, ExecutablePathSearchTests | – | 8 + 1 | 셸 경로 결정과 거부, 표준 셸 신뢰, System32 OpenSSH, 환경 변수 이름, `~` 확장, 옵션으로 읽히는 값 제거, `ConPtyStartInfo.ForLaunch`, 현재 폴더와 상대 PATH 항목 무시(PATH를 바꾸므로 병렬 실행 안 함) |
| (Windows 전용) SshPseudoconsoleTests | – | 이론 행 2개 | 실행 사양 → ConPTY(번들/기본, 30열) → 실제 `ssh.exe` → 출력 버퍼 → 감지기. 아래 "SSH 출력과 줄 접힘" 참고 |
| MCPWireFixtureTests | 1 | 5 | Swift가 JSON 값 58개와 요청 24개의 해석, 값 40개의 출력(라우터의 들여쓴 형식, 서버의 압축 형식), 응답 4개, 도구 21개와 리소스 목록을 `Tests/Fixtures/mcp/wire-macos.json`에 고정하고 C#이 재현. 도구 설명은 아래 18의 두 곳만 다름 |
| MCPRouterFixtureTests | 1 | 1 | Swift 라우터가 `workspace-macos.json`(엄격 모드, 세션 없음, 영어)에 대해 답한 요청 57개를 `Tests/Fixtures/mcp/router-macos.json`에 고정하고, C# 라우터가 같은 순서로 같은 JSON(도구 결과 문자열 포함)을 내는지 확인. JSON-RPC 메서드, 리소스, 목록 도구, 각 도구의 인자·조회 오류, 만들기와 이름 바꾸기. 파일 경로와 시각이 들어가는 내보내기·스냅샷 결과는 옮긴 macOS 테스트가 맡음. 다른 것은 아래 25 하나. Swift 쪽은 언어를 바꾸므로 한 번에 하나씩 도는 `LocalizationTests` 스위트에 넣음 |
| (Windows 포트) MCPToolRouterTests | – | 18 + 26 | 사실 18건과 이론 행 26개: 알림·`initialize`·`ping`·없는 메서드, 도구 21개, 리소스 목록의 이름 인코딩(Foundation `urlPathAllowed`)과 읽기 오류, 퍼센트 디코딩, 분할 창 세션을 이름으로 고르지 않음, 세션 id 접두어, 승인 화면에 지금까지 친 한 줄 전체가 보임, 줄 끝 전송(아래 20), 끊긴 세션의 종료 코드, 브로드캐스트 제외와 읽기 전용, 포커스 세션의 작업 폴더, 목록 필터, 범위 밖 `ssh_port`, 시작하지 못한 터미널을 남기지 않음(아래 19), 나눠 보낸 명령을 셸이 실행할 줄로 판정(아래 26) |
| (Windows 포트) TerminalControlKeyTests | – | 이론 행 44개 | `send_input`의 `key` 이름. 결합 문자와 켈빈 기호 같은 경계는 Swift로 확인한 값 |
| (Windows 전용) HeadlessSessionManagerTests | – | 7 + 12 | 실제 cmd/Windows PowerShell(번들/기본 ConPTY)로 명령 실행과 출력, 줄 끝은 CR에서만, 여러 줄 명령과 시작 명령이 판정한 줄 그대로 실행됨(아래 20), 입력 중인 줄을 지우는 키와 남기는 키(아래 26), 종료 코드와 다시 열기, 재연결, 시작하지 못하는 프로그램(아래 19) |
| MCPHTTPFixtureTests, MCPAuthStoreTests | 2 | 이론 행 2개 + 7 | Swift 서버가 원시 HTTP 요청 136개(인증 변경 3단계를 더해 139단계)에 답한 내용을 `Tests/Fixtures/mcp/http-macos.json`에, `mcp-auth.json`과 클라이언트 설정 문자열, 손으로 쓴 인증 파일 15개를 읽은 결과를 `auth-macos.json`에 고정. 경로와 순서, Bearer 변형, JSON-RPC 본문, 요청 해석(메서드 대소문자, `Content-Length`를 Swift `Int`로 읽기, BOM, 잘못된 UTF-8, 16 KiB 경계, 쓰기 반쪽 닫기), Host 22개, Origin 37개, 인증 변경. JSON 본문은 Swift `JSONEncoder`의 키 순서가 실행마다 달라 해석한 값으로 저장. C#은 같은 바이트를 한 번에, 또 세 번에 나눠 보내 헤더 전체와 본문이 같은지 확인. 다른 것은 아래 27의 Origin 3개. 인증 저장소 추가 5건: 포트가 바뀌어도 토큰 유지, 설정이 없는 파일 교체, 잠긴 파일 때문에 토큰을 바꾸지 않음(32), 파일 권한(Windows는 `%LOCALAPPDATA%` 아래 파일의 ACL이 사용자·SYSTEM·Administrators만인지 일반 권한 실행에서도 확인), Windows 도우미 경로 이스케이프(33). Swift 쪽은 `LocalizationTests` 스위트 |
| (Windows 포트) MCPHTTPServerTests | – | 10 + 8 | 사실 10건과 이론 행 8개: 127.0.0.1에서만 받음(이 컴퓨터의 다른 주소로는 연결 안 됨)과 상태 변화, 쓰는 중인 포트는 `Failed`, 같은 포트로 다시 시작(서버가 닫아 TIME_WAIT에 있는 연결, 답을 받고도 클라이언트가 닫지 않은 연결, 승인을 기다리는 연결이 남아 있어도 `Running`)(30), 15초(테스트는 0.3초) 안에 요청을 다 보내지 않으면 답 없이 닫음, 4 MiB + 16 KiB 경계(한 바이트 넘으면 413), 중첩 511단계는 200·512단계와 100,000단계는 400, 스트림 32개 제한과 클라이언트가 닫은 자리 재사용·`Stop`에서 닫기(스트림의 연결도 바로 놓아 `WhenConnectionsClosed`가 기다리지 않음), 라우터 호출이 넘겨받은 스케줄러에서 돌고 승인을 기다리는 동안 다른 요청에 답함(34), 라우터가 처리 중인 요청은 `Stop` 뒤에도 답하고 그 답을 쓰고 연결을 닫을 때까지 `WhenConnectionsClosed`가 기다림, 같은 이름 `create_terminal` 8개 동시 요청에 하나만 생성, `HttpClient`로 `initialize`·`tools/list`·알림·`/health`, macOS `SecurityHardeningTests`의 원시 요청 4개, 라우터가 던진 예외는 JSON-RPC 내부 오류로 답함(35) |
| (Windows 포트) MCPHTTPRequestReaderTests | – | 4 + 38 | 요청 해석의 정확한 경계: 헤더 16,384/16,385바이트, 빈 줄을 기다리는 한계, 크기 초과를 먼저 판정, `Content-Length` 8가지, Swift `Int(_:)` 규칙 22가지(부호, 64비트 경계, 공백·아랍 숫자·전각 숫자·U+2212 거부), 남는 바이트 무시, 헤더 이름·값 다듬기(탭, NBSP), 결합 문자가 붙은 콜론, BOM 하나만 건너뜀, 잘못된 UTF-8(과잉 길이, 서로게이트) |
| SecurityHardeningTests | 3 | 1 | 원시 HTTP 부분은 `MCPHTTPServerTests`, 파일 권한은 `MCPAuthStoreTests`와 `WorkspaceStoreTests`가 맡음. 라우터 부분(SSH 옵션 주입, 표준이 아닌 셸 승인, 읽기 전용 그룹, 그룹 이동으로 권한 올리기, 나눠 보낸 `rm -rf`, 특수 키 가리기)은 Windows에서 실제 cmd.exe, 다른 OS에서 메모리 속 세션으로 돌림. 표준이 아닌 셸은 `notepad.exe`, 입력 중인 줄은 `ctrl+u` 대신 `ctrl+c`로 지움(26). cmd.exe가 뜨기 전에 `ctrl+c`가 가면 cmd.exe가 끝나므로(일반 권한 실행에서 재현, macOS의 `/bin/sh`와 SIGINT도 같은 경합) 프롬프트를 기다린 뒤 입력 |
| (Windows 전용) MCPServerIntegrationTests, SessionManagerMCPTests | 5 | 4 × 2 + 1 | 실제 cmd.exe로 HTTP 전체 흐름(`HttpClient`), 이름 바꾼 탭 제목, 분할 세션을 세션 id로만 고르기, 끊김 감지와 같은 세션 id로 재연결. 같은 시나리오를 창 없는 관리자와, UI 스레드(`TestUIThread`)에 속한 `SessionManager`에서 돌림. 뒤쪽은 라우터와 HTTP 서버의 호출을 앱처럼 UI 스레드의 스케줄러로 넘기므로, 스레드를 벗어난 호출이 있으면 실패함(44). 뒤쪽에는 앱처럼 코디네이터를 붙이고 시나리오 하나를 더 돌림: 도구로 연 터미널은 탭이 생기지만 포커스를 가져가지 않고, `read_focused_terminal`은 사용자가 탭을 고른 뒤에야 그 세션을 돌려주며, 닫은 세션의 탭은 사라지고, `rename_terminal`의 `new_group` 이동은 탭을 옛 그룹에 남김(macOS와 같음, 라우터가 코디네이터를 거치지 않음). 명령 시간 제한은 macOS의 3초 대신 10초, 위험 명령은 `rd /s /q`, 종료는 `echo … & exit 255`. stdio 브리지 테스트는 모든 OS에서 도는 `StdioBridgeTests`로 옮김 |
| (Windows 포트) SessionManagerTests | – | 15 + 2 | UI 스레드에서 실제 cmd/PowerShell로: 탭 열기와 재사용, 엔진에서 화면 읽기(보이는 줄, 스크롤백, 더 긴 줄 수는 출력 버퍼), 끝난 프로그램의 안내와 모드 해제(41), 다시 시작한 프로그램은 빈 화면에서 시작하고 이전 내용은 스크롤백에(40, 번들/기본 ConPTY), 재연결 진행 표시와 지우기, 재연결 중 닫힌 세션, 자동 재연결 취소, 승인 대기 표시, 시작 명령은 사용자 입력으로 알리지 않음, 닫을 때 뷰가 엔진보다 먼저 놓음, 시작하지 못하는 프로그램(43), 뷰의 격자 크기를 다음 프로그램이 받음, PowerShell 7의 화면 지우기 뒤 창 크기를 바꿔도 내용이 돌아오지 않음(47), 포커스와 작업 폴더, UI 스레드에 컨텍스트가 없을 때 시작한 작업도 UI 스레드로 돌아옴, 다른 스레드 호출은 예외(44) |
| (Windows 포트) WorkspaceTabsTests | – | 11 | macOS 코디네이터의 탭 부분에는 테스트가 없어 그 코드가 하는 일을 고정. 모든 OS: 포커스를 요청한 탭만 선택을 가져감, 이미 보이는 세션은 탭을 더 만들지 않고 포커스만, 세션을 빼면 분할이 접히고 빈 탭이 사라짐, 창·탭을 닫으면 다른 곳에 보이지 않는 세션만 돌려줌, 분할은 보이는 탭에서만, 뷰에서 온 포커스는 선택된 탭에서만 따라감, 같은 그룹 안 이동과 이웃 탭 순환, 터미널의 그룹 이동에 탭이 따라감, 탭 제목, 이미 선택된 것을 고르면 바뀌지 않음 |
| (Windows 포트) AppCoordinatorTests | – | 12 | UI 스레드에서 실제 cmd로: 열면 `Changed` 뒤 `FocusRequested`, 다시 열면 포커스만, 창·탭을 닫으면 보이지 않는 세션이 끝남(바깥 작업 하나에 `Changed` 한 번), 다른 곳에서 닫힌 세션의 창이 빠짐, 뷰가 받은 포커스는 포커스를 다시 요청하지 않음, 그룹 이동과 삭제에 탭이 따라가고 거부된 삭제는 알림만 하고 탭과 선택을 둠(45), `exit 3` 뒤 포커스 세션 재연결, 다른 스레드의 가져오기(지운 터미널을 닫고 `local-main`을 엶), 새 로컬 터미널 이름, 편집 창 저장(그룹을 바꾸면 탭이 따라가고 세션 이름이 바뀌며, 새 터미널은 탭으로 열림; 그 사이 지워진 터미널은 이유를 돌려줌), `Dispose` 뒤 콜백 해제, 다른 스레드 호출은 예외 |
| (Windows 포트) SidebarEditingTests | – | 15 | 모든 OS: 검색(빈 검색은 전부, 이름·부제·SSH 호스트를 대소문자 무시, 그룹 이름이 맞으면 그 그룹 전부, 한글 등 글자 단위로만 일치), 행의 위·아래 절반에 놓기, 새 터미널의 종류(그룹 이름에 ssh가 있거나 모두 SSH면 SSH), 저장할 때 칸 다듬기와 Swift `Int(text) ?? 22`의 포트, 빈 셸은 빈 채로, 추가 인자는 유니코드 공백으로 나눔, 이름 오류와 저장 가능 여부, 편집이 창에 없는 값(`sortOrder`·`colorTag`)을 남김, 그 사이 지워진 터미널·그룹은 저장소 오류, 새 그룹의 macOS 기본값과 중복 이름, 그룹 편집이 순서·접힘을 남김, 지워진 그룹 저장은 메시지 |
| (Windows 포트) GroupBroadcastTests | – | 4 | 모든 OS 2건: 바의 상태(첫 그룹이 대상, 사이드바의 그룹 선택은 실시간 키가 꺼졌을 때만 대상과 칩을 바꿈, 그룹 버튼은 켜져 있어도 바꿈, 바의 선택 상자는 칩을 둠, 중지는 바를 둠, 숨기거나 닫으면 실시간 키가 꺼짐, 바뀐 것만 `Changed` 한 번), 대상이 없을 때 보이면 첫 그룹, 지운 그룹은 대상으로 남고 보낼 곳이 없음. Windows 2건(실제 cmd 세션 다섯: 고른 터미널 둘 중 하나는 분할로 두 세션, 칩으로 뺀 터미널, 다른 그룹, 열지 않은 터미널): 명령은 다듬어 각 세션에서 한 번 실행되고 줄바꿈은 Enter, 빈 명령이나 받을 터미널이 없으면 보내지 않음, 실시간 키는 고른 다른 세션에 한 번(같은 터미널의 다른 세션 포함), 뺀 터미널·다른 그룹·MCP 입력은 미러링하지 않음, 중지·닫기 뒤에도 미러링하지 않음. 변이 5개 모두 실패(50) |
| (Windows 포트) SpecialKeyTriggerTests | – | 5 | macOS `triggerSpecialKey`에는 테스트가 없어 그 코드가 하는 일을 고정. 모든 OS 3건: 빈 슬롯은 그 슬롯으로 창을 열고 입력하지 않음, 세션이 없으면 알림이 키 이름을 담음, UI 스레드의 변경은 바로·다른 스레드의 MCP 허가는 UI 스레드에서 `SpecialKeysChanged`. Windows 2건(실제 cmd): 끝난 포커스 세션(포커스와 컨트롤러는 그대로)은 받지 않고 기본 이름의 알림, 실시간 키를 켠 세션 둘에서 키는 포커스 세션에서 한 번 실행되고 다른 세션으로 미러링되지 않으며 작업 공간 파일에 값이 없음. 변이 5개 모두 실패(51) |
| (Windows 포트) MCPCoordinatorTests | – | 6 | UI 스레드에서 실제 cmd와 HTTP 클라이언트로: 시작하면 작업 공간 옆 토큰으로 듣고 토큰 없는 요청은 401, 멈추면 연결 거부, 다시 시작해도 같은 토큰. 다른 프로그램이 잡은 포트는 `Failed`(알림 없음), 풀리면 다시 시작. 잠긴 토큰 파일은 서버 꺼짐·`Failed`·경로를 담은 알림이고 서버 자신의 `Stopped` 알림이 이를 덮지 않음, 토큰은 바뀌지 않음. 대기 요청은 터미널을 승인 대기로 표시하고 주의를 한 번 요청, 항상 허용은 프로필을 자동 승인으로 바꾸고 명령이 실행됨. 타이머 스레드의 시간 초과가 UI 스레드에서 처리되어 표시가 풀림. 종료하면 대기 중인 `run_command`·사전 승인·특수키 클라이언트가 모두 종료 사유를 받고 명령은 실행되지 않음. 그 답은 `WhenClientsAnswered`가 끝난 뒤 UI 스레드가 더 돌지 않아도 도착함(앱의 디스패처가 멈추는 것과 같은 상황). 모든 알림은 UI 스레드에서. 변이 6개(큐 이벤트를 넘기지 않음, 토큰 실패 표시 덮음, 종료 시 거절 안 함, 해결 뒤 표시 그대로, 항상 허용이 프로필을 안 바꿈, 답을 쓰기 전에 끝나는 `WhenClientsAnswered`)가 각각 실패함 |
| FocusContextTests | 9 | 8 + 7 | 사실 8건과 이론 행 7개. 작업 폴더를 따라가는 2건은 Windows에서 실제 cmd.exe(`cd nested && …`)로 돌림. 추가: 제목에 붙는 폴더를 `\`로도 나눔(`C:\…`, `C:/…`), `gitdir:` 파일의 Git for Windows 형태(`C:/…`)·상대 경로·CR LF(36), 프로세스의 현재 폴더 읽기(37, Windows 전용) |
| FocusContextFixtureTests | 1 | 5 | Swift 제공자가 만든 결과를 `Tests/Fixtures/mcp/focus-context-macos.json`에 고정하고 C#이 재현: 요청의 `maxCharacters` 27개(UTF-16 하나 포함), 도구 응답 18개, 응답 26개(바이트까지 같음), 최근 줄 20개, 오류 응답. `JSONSerialization`과 Swift `as?` 변환을 따름: `true`는 1(→ 500), `isError: 1`은 오류, `focused`는 `1`·`1.0`도 참, `content`에 객체가 아닌 항목이 있으면 전체 거부, 반복된 키는 처음 값. 끝 공백은 ICU `\s`(Unicode `White_Space`), CR LF는 문자 하나, 제목이 폴더를 이미 담았는지는 문자(그래핌) 단위 정준 등가로 판단 |
| (Windows 포트) StdioBridgeTests | 1 | 4 | macOS `stdioBridgeForwardsJSONRPCOverStdinStdout`(통합 테스트 스위트)의 포트. MCP 클라이언트처럼 파이프와 창 없는 콘솔로 `zdmcpterm-mcp` 실행: 한글이 콘솔 코드 페이지와 상관없이 UTF-8로 오감, 알림은 출력 없음, 빈 줄 건너뜀, 마지막 줄 끝 없음, CR LF. 환경 변수와 그보다 앞서는 인자, 잘못된 토큰은 -32001, 앱이 없으면 -32000, 잘못된 주소는 종료 코드 1, `focus-context` 전체 흐름(한글 제목, Git 브랜치). 세션은 메모리 속 세션이라 모든 OS에서 돌림 |
| (Windows 포트) CommandRunnerTests | 21 | 13 | Swift는 (라우터를 거치는 `CommandToolTests` 포함) 실제 zsh·bash·sh로, C#은 표식을 흉내 내는 메모리 속 셸로: 출력이 멈춰도 끝까지 기다림과 종료 코드, 시간 초과 뒤 실행 중 거절, `wait_for`(입력한 명령의 에코는 제외, 끝나지 않는 정규식은 시간 초과로 끊음), 표식이 없으면 `null`, 잘린 출력, 나뉘어 온 표식 |
| (Windows 전용) ShellIntegrationTests | – | 1 + 8 | 모든 OS 1건: 아는 셸에만 표식을 넣음. 이론 행 8개: 실제 cmd·PowerShell 7·PowerShell 5.1·Git Bash(번들/기본 ConPTY)로 완료, 종료 코드, 여러 줄, 실행 중 판정 |
| POSIXPTYProcessTests | 1 | – | macOS 전용. Windows는 `LocalTerminalSessionTests`(ConPTY) |

결과(2026-12-12, 명령 완료 판정): C# 638개 — Mac 535 통과 / 103 건너뜀(Windows 전용), VM 관리자 권한 630 통과 / 8 건너뜀(Git Bash 2개, 실제 업로드 서버나 POSIX 셸이 필요한 업로드 6개). VM 일반 권한(2026-12-14) 628 통과 / 10 건너뜀(Git Bash 2개, 업로드 6개, 심볼릭 링크 2개). Swift 111개 전체 통과.

결과(2026-12-08, UI 6f-2 단계): C# 585개 — Mac 494 통과 / 91 건너뜀(Windows 전용), VM 관리자 권한 585 통과, VM 일반 권한 583 통과 / 2 건너뜀(심볼릭 링크 2개). 창은 VM 창 점검으로 판정했습니다(위 6f-2).

결과(2026-12-08, UI 6c 단계): C# 552개 — Mac 474 통과 / 78 건너뜀(Windows 전용), VM 관리자 권한 552 통과, VM 일반 권한 550 통과 / 2 건너뜀(심볼릭 링크 2개). 창(App)에는 단위 테스트가 없고 위 VM 창 확인으로 판정했습니다.

결과(2026-12-08, UI 6b 단계): C# 552개 — Mac 474 통과 / 78 건너뜀(Windows 전용), VM 관리자 권한 552 통과, VM 일반 권한 550 통과 / 2 건너뜀(심볼릭 링크 2개). Swift 쪽은 바뀐 것이 없어 다시 돌리지 않았습니다. 일부러 바꿔 실패하는 C# 테스트 수: 바뀐 것이 없어도 `Changed` 내기 2, 도구로 연 터미널이 포커스를 가져가기 1, 다른 스레드의 가져오기를 그 스레드에서 처리 1, 거부된 그룹 삭제의 알림 빼기 1, 거부된 그룹 삭제에도 macOS처럼 탭 정리하기 1(45, 6c 단계에서 추가).

결과(2026-12-08, UI 6a 단계): C# 530개 — Mac 463 통과 / 67 건너뜀(Windows 전용), VM 관리자 권한 530 통과, VM 일반 권한 528 통과 / 2 건너뜀(심볼릭 링크 2개). Swift 71개 전체 통과. 일부러 되돌려 실패하는 C# 테스트 수: 다시 시작 전 엔진 준비(40) 빼기 3, 종료 때 모드 해제(41) 빼기 1, UI 스레드 관리자를 쓰는 HTTP 서버에 UI 스레드 스케줄러 대신 기본 스케줄러 주기 1, 시작 명령을 `ThreadAffinity.Run` 없이 시작 1, `run_command`를 `ThreadAffinity.Run` 없이 시작 1(44).

결과(2026-12-08, Focus Context와 stdio 브리지 단계): C# 510개 — Mac 463 통과 / 47 건너뜀(Windows 전용), VM 관리자 권한 510 통과, VM 일반 권한 508 통과 / 2 건너뜀(아래와 같은 심볼릭 링크 2개). Swift 71개 전체 통과. 일부러 되돌려 실패하는 C# 테스트 수: 끝 공백을 공백·탭·LF로만 보기 2, `as? Bool`에서 숫자 빼기 2, 객체가 아닌 `content` 항목 허용 1, 제목이 폴더를 담았는지 UTF-16으로 보기 1, `\`로 나누기 빼기 1, `gitdir:` 줄을 LF로만 나누기 1, UTF-16 요청 변환 빼기 1, `as? Int`에서 bool 빼기 1, 최근 줄을 UTF-16 줄바꿈에서 자르기 2, 브리지 출력을 콘솔 코드 페이지로 쓰기 2(VM), 라우터 예외 처리 빼기 1.

결과(2026-12-08, HTTP 서버 단계): C# 482개 — Mac 438 통과 / 44 건너뜀(Windows 전용), VM 관리자 권한 482 통과, VM 일반 권한 480 통과 / 2 건너뜀(아래 라우터 단계와 같은 2개). Swift 70개 전체 통과. 일부러 되돌려 실패하는 C# 테스트 수: 라우터 호출을 기본 스케줄러로 1, Origin 사용자 정보를 첫 `@`까지로 2, Origin 스킴 확인 빼기 2, 대괄호 Host 처리 빼기 2, 헤더 콜론을 문자 단위가 아닌 UTF-16 단위로 찾기 3, BOM 건너뛰기 빼기 3, 잠긴 인증 파일을 없는 파일로 보기 1, Bearer 토큰 다듬기 빼기 2.

결과(2026-12-08, 라우터 단계): C# 412개 — Mac 372 통과 / 40 건너뜀(Windows 전용), VM 관리자 권한 412 통과, VM 일반 권한 410 통과 / 2 건너뜀(심볼릭 링크 생성에 개발자 모드나 관리자 권한 필요). Swift 68개 전체 통과. 라우터 픽스처의 기대값 하나를 바꾸면 C# 테스트가 실패하는 것도, 아래 26의 수정(거절 뒤 줄 유지와 `run_command` 판정, `ctrl+u`)을 하나씩 되돌리면 라우터 테스트 2개가, 2048글자 자르기를 되돌리면 1개가 실패하는 것도 확인했습니다. 분류기의 두 차이점(아래 6, 9의 줄바꿈)을 일부러 되돌리면 C# 테스트 6개가, 줄 합치기(9)를 끄면 7개가 실패하는 것도 확인했습니다.

픽스처는 `ZD_WRITE_FIXTURES=1 swift test --filter TerminalTextFixtureTests`로 다시 씁니다. 평소에는 Swift 테스트가 파일과 현재 macOS 출력이 같은지 확인하므로, macOS 쪽 동작이 바뀌면 Swift 테스트가 먼저 실패합니다.

### SSH 출력과 줄 접힘

감지기는 줄 단위로 문구를 찾고, macOS는 연결 중 출력 조각마다 "사전 인증 문구로 설명되지 않는 줄이 있으면 연결됨"으로 판정합니다. 그래서 ConPTY가 창 너비에서 줄을 나누거나, 줄 중간에서 조각을 나누거나, 크기 변경 뒤 화면을 다시 그리며 줄을 새 너비로 자르면 상태가 너무 일찍 "실행 중"이 될 수 있습니다. 실제 `ssh.exe`로 번들 ConPTY와 Windows 기본(inbox) ConPTY를 모두 확인했습니다(`SshPseudoconsoleTests`, `LocalTerminalSessionTests.SshHostKeyPromptStaysAPromptThroughResizes`).

- 첫 출력: 30열 창에서도 두 방식 모두 접힌 줄을 CRLF 없이 한 줄로 보냈고, 호스트 키 안내 네 줄은 한 조각으로 왔습니다.
- 크기 변경(60 → 30 → 100열): 번들 ConPTY는 아무것도 다시 보내지 않았습니다. 기본 ConPTY는 보이는 화면 전체를 다시 보냈지만(`\e[H`부터 줄마다 `\e[K`) 30열에서도 논리 줄을 자르지 않았습니다.
- 두 경우 모두 연결됨으로 판정된 조각이 없었고, 프롬프트는 계속 호스트 키 확인으로 감지됐습니다.

그래서 감지기는 macOS와 같은 원시 출력에서 동작하고, MCP 읽기 도구도 macOS처럼 출력 버퍼(`LocalTerminalSession.OutputBuffer`)를 읽습니다. 단, 번들 ConPTY를 시작하지 못해 기본 ConPTY로 돌아간 경우에는 크기를 바꿀 때마다 화면 내용이 버퍼에 한 번 더 들어가므로, `read_terminal_output`이 같은 줄을 다시 돌려줍니다.

Windows가 이름 풀이 오류 뒤에 붙이는 설명은 시스템 언어로 나옵니다(한국어 Windows에서는 "알려진 호스트가 없습니다."). 감지기는 OpenSSH가 영어로 쓰는 앞부분만 봅니다. VM에서는 `.invalid` 이름 풀이가 약 11초 걸려 이 테스트가 행마다 11초쯤 걸립니다(번들 ConPTY가 시작할 때 보내는 `\e[c` 질의를 보내지 않는 기본 ConPTY도 같은 시간이 걸리므로 질의 때문은 아닙니다).

### macOS와 일부러 다르게 한 점

1. 읽을 수 없는 `workspace.json`: macOS는 읽기나 디코딩에 실패하면 빈 상태에서 기본값을 만들어 저장하므로 원래 파일을 덮어씁니다. Windows는 둘을 나눕니다.
   - 내용이 디코딩되지 않으면 원래 파일을 `workspace.json.unreadable-<시각>`으로 옮겨 두고 기본값으로 시작하며, `LoadError`/`PreservedUnreadablePath`로 UI에 알립니다. 옮기지도 못하면 저장을 막습니다.
   - 파일을 열 수 없으면(다른 프로그램이 공유 없이 열어 둠, 권한) 내용은 멀쩡할 수 있으므로 그대로 두고 저장을 막습니다(`IsSaveBlocked`). 공유 위반은 잠깐 재시도하고, 나중에 `Load()`가 성공하면 저장이 다시 됩니다. 그동안 앱은 메모리의 기본값으로 동작하므로 UI가 이 상태를 알려야 합니다.
2. 대소문자만 다른 이름이 있을 때 replace 가져오기: macOS는 `Dictionary(uniqueKeysWithValues:)`에서 중단됩니다(손으로 고친 파일에서 가능). Windows는 앞의 것을 기준으로 id를 유지하고 나머지는 제거 대상으로 셉니다.
3. 내보내기 보호 경로: macOS는 표준화한 경로 문자열을 대소문자 구분으로 비교하므로, 대소문자를 구분하지 않는 기본 APFS에서 `Workspace.json`으로 내보내면 `workspace.json`을 덮어쓸 수 있습니다. Windows는 대소문자 무시, 슬래시 종류, `..`, 끝의 점과 공백, `\\?\`/`\\.\` 접두사, 명명된 스트림(`::$DATA`), 파일 id(짧은 이름, 링크, 하드 링크)까지 같은 파일로 봅니다.
4. 스냅샷 이름: macOS 규칙에 Windows 파일 이름 규칙을 더했습니다. `<>:"|?*`(특히 `:`는 명명된 스트림에 쓰게 됨)와 `CON`, `NUL`, `COM1` 같은 장치 이름(`com1.backup`처럼 확장자가 있어도)을 거부합니다.
5. 변경 알림: macOS의 `@MainActor @Observable` 대신 잠금 하나로 스레드 안전하게 하고, 잠금을 푼 뒤 `Changed`/`InventoryImported` 이벤트를 변경한 스레드에서 한 번씩 냅니다(중첩 호출도 한 번).
6. 검사하지 못한 사용자 패턴: macOS는 컴파일되지 않는 정규식을 건너뛰므로, 차단 패턴을 잘못 쓰면 아무것도 막지 않습니다. Windows는 컴파일되지 않거나 250ms 안에 끝나지 않는 패턴을 "일치"로 봅니다. 차단 패턴이면 모든 명령을 막고(사유: "차단 패턴을 검사하지 못해 명령을 차단했습니다"), 확인 패턴이면 확인을 요청합니다. 설정 화면은 `CommandRiskClassifier.PatternError`로 저장 전에 알려야 합니다.
7. PowerShell/cmd 위험 패턴: POSIX 목록에 Windows 패턴 18개(재귀 삭제, 다운로드 후 실행, 인코딩/정책 우회 실행, 디스크·부팅·섀도 복사본, 전원, 권한 상승, 작업/서비스/Run 키 지속성, Defender·방화벽·이벤트 로그 변경, 계정·권한 변경, 강제 종료, 스크립트 호스트)를 더해 모든 터미널에 적용합니다. 터미널 종류로 셸을 알 수 없기 때문입니다(로컬 프로필이 WSL bash일 수 있고, SSH 대상이 Windows일 수 있음). 대소문자 무시, 줄인 매개변수(`-r`, `-rec`, `-enc`, 각 매개변수 이름의 접두어만), 별칭(`rm`, `ri`, `del`, `rd`)을 받고, POSIX 목록이 이미 잡는 명령(`rm -rf`, 소문자 `shutdown`)은 다시 적지 않습니다. 패턴은 다음 `;`, `|`, `&`가 아니라 줄 끝까지 봅니다. 따옴표 안의 인자에 이 문자가 들어갈 수 있기 때문입니다(`Remove-Item "C:\R&D" -Recurse`). 그래서 뒤 문장의 플래그 때문에 걸리는 경우가 생기는데, 이때는 확인만 요청합니다. `docker run --rm`처럼 `-`로 시작하는 단어 안의 `rm`은 삭제 명령으로 보지 않습니다. 이름이나 문자열 조합으로 피할 수 있는 휴리스틱이라는 점은 POSIX 목록과 같고, 모두 확인받으려면 엄격 모드를 씁니다.
8. POSIX 목록 두 군데:
   - `sudo`: macOS는 `sudo`/`su`/`doas`를 맨 앞이나 `;`, `&`, `|` 뒤에서만 찾아 `"ls\nsudo x"`와 `"  sudo x"`를 놓칩니다(Swift에서 확인). Windows는 줄바꿈 뒤와 앞 공백도 봅니다.
   - `rm`: macOS는 `f` 옆의 `r`을 소문자로만 찾아 `rm -Rf`와 `rm -fR`을 놓칩니다(Swift에서 확인). Windows는 `R`도 봅니다.
9. 명령을 세 형태로 검사: 원문, 줄바꿈을 `\n`으로 바꾼 형태, 이어지는 줄을 합친 형태 중 하나라도 맞으면 일치로 봅니다(`CommandRiskClassifier.Forms`).
   - 줄바꿈 해석: ICU(macOS)는 `\r`, `\r\n`, U+2028도 줄 끝으로 보고 .NET은 `\n`만 봅니다. 그대로 두면 `(?m)^rm` 차단 패턴이 `"echo\rrm -rf /"`(터미널에서는 두 줄)를 놓칩니다.
   - 줄 이음: 패턴은 줄바꿈에서 멈추므로, 긴 명령을 여러 줄로 나누면 다음 줄의 플래그를 보지 못합니다. 줄 끝의 `` ` ``(PowerShell), `^`(cmd), `\`(POSIX 셸)는 지우고 다음 줄과 합칩니다. 줄 끝의 `|`, 다음 줄 처음의 `|`도 합칩니다. 그래서 `"rm \\\n-rf /x"`는 `"rm  -rf /x"`로도 검사합니다. macOS는 bash 형태(`rm \` 다음 줄 `-rf /x`)를 놓칩니다(Swift에서 확인).
10. 승인 대기열: 응답 대기를 등록한 뒤 `ApprovalRequested`를 내므로 처리기 안에서 바로 응답해도 됩니다(macOS는 이 경우 시간 초과까지 기다림). 승인과 시간 초과가 겹쳐도 결정은 한 번만 나고, 늦은 응답은 `false`를 돌려주며 아무것도 바꾸지 않습니다.
11. 특수키: macOS처럼 메모리에만 둡니다(DPAPI나 자격 증명 관리자에 저장하지 않음). C# 레코드의 기본 `ToString`이 값을 출력하므로 `SpecialKeySlot`은 값을 빼고 출력합니다.
12. 실행 파일 결정: `CreateProcess`는 이름만 받으면 앱 폴더와 현재 폴더를 PATH보다 먼저 찾으므로, 그곳에 심어 둔 `ssh.exe`나 `pwsh.exe`가 실행될 수 있습니다. 그래서 셸과 ssh는 `ExecutablePath.Resolve`로 절대 경로를 정해 넘깁니다.
    - 이름은 System32, Windows 폴더, 절대 경로인 PATH 항목 순서로 찾고, 확장자가 없으면 `.exe`를 붙입니다. 현재 폴더와 상대 경로 PATH 항목은 보지 않습니다.
    - 상대 경로(`.\x.exe`, `C:x.exe`)와 명령줄(`pwsh -NoLogo`)은 거부하고 터미널을 시작하지 않습니다(`FileNotFoundException`). 셸 설정은 프로그램 하나의 경로입니다.
    - ssh는 `System32\OpenSSH\ssh.exe`를 먼저 씁니다. macOS는 `/usr/bin/ssh`로 고정입니다.
    - 실행 사양의 환경 변수 이름은 Windows에서 대소문자를 구분하지 않습니다(`term`이 있으면 `TERM`으로 덮어씀). `ConPtyStartInfo.ForLaunch`는 사양의 환경만 넘기고 앱 프로세스의 나머지 변수는 지웁니다.
13. 표준 셸 신뢰: macOS는 경로 문자열을 `/etc/shells` 등과 비교합니다. Windows는 `Resolve`로 실제로 실행될 파일을 정한 뒤, 관리자만 쓸 수 있는 설치 폴더의 cmd, Windows PowerShell(64/32비트), WSL, PowerShell 7, Git Bash 경로와 대소문자 무시로 비교합니다. 짧은 이름(8.3)이나 링크처럼 다른 표기는 확인을 한 번 더 받을 뿐입니다.
14. 로컬 셸 인자: macOS는 로그인 셸(`-l`)로 시작합니다. Windows 셸에는 그런 구분이 없으므로 인자 없이 시작합니다.
15. 붙여넣은 이미지 위치: macOS는 임시 폴더(사용자별 `$TMPDIR`)에 0600으로 씁니다. Windows의 `%TEMP%`는 공유 폴더를 가리킬 수 있으므로 `%LOCALAPPDATA%\zdmcpterm\paste`에 쓰고, 그 폴더가 물려받는 ACL(사용자, SYSTEM, Administrators)로 비공개를 지킵니다. 다른 프로그램이 연 파일은 Windows가 지우지 못하므로 정리할 때 건너뛰고 다음 정리에서 다시 시도합니다. 셸에 붙여넣을 경로 표기(`ShellEscaped`)는 POSIX 셸용만 옮겼고, cmd/PowerShell용은 붙여넣기를 UI에 연결할 때 받는 프로그램에 맞춰 정합니다.
16. 작업 폴더 조회: macOS의 `ProcessWorkingDirectory`(`proc_pidinfo`로 셸의 현재 폴더 읽기)는 옮기지 않았습니다. PowerShell의 `Set-Location`은 프로세스의 현재 폴더를 바꾸지 않으므로 같은 방법이 맞지 않습니다. Windows는 셸 통합(OSC 7, OSC 9;9)으로 받을 계획이며, 5단계의 Focus Context는 현재 폴더가 없을 수 있다고 보고 만듭니다.
17. MCP 요청의 숫자: macOS는 정수 인자를 `Int(double)`로 바꾸므로 64비트를 넘는 값(`"lines": 1e300`)에서 앱이 멈춥니다. Windows는 이런 값을 정수가 아닌 것으로 봅니다(`JSONValue.IntValue`가 null). 해석 규칙 나머지는 macOS와 같습니다(`1.0`과 `1e2`는 정수, 끝 쉼표 허용, 중복 키는 첫 값).
18. 도구 설명: 두 곳만 바꿨습니다(`MCPToolRegistry.WindowsDescriptions`). `create_terminal`의 `shell`은 Windows 기본 셸(PowerShell 7, 없으면 Windows PowerShell)과 이름 찾기 규칙(12)을, `send_input`의 `text`는 줄 끝 변환(20)을 설명합니다. 나머지 도구 이름, 설명, 스키마는 macOS와 같습니다.
19. 시작하지 못하는 프로그램: macOS에서 가져온 프로필의 `/bin/zsh`나 없는 작업 폴더처럼 프로그램을 시작할 수 없으면, 세션 관리자는 `TerminalSessionError.FailedToStart`를 던지고 MCP는 "Failed to start terminal session: …" 오류를 돌려줍니다. 새로 열던 세션은 남기지 않습니다. 끝난 세션을 다시 시작하다 실패하면 그 세션은 종료 코드 없는 "끊김" 상태로 남습니다. macOS 헤드리스 관리자는 다시 시작에 실패해도 세션을 "실행 중"으로 둡니다. `create_terminal`에서 바로 열다가 실패하면 방금 저장한 터미널도 지웁니다(macOS는 남김). MCP에는 저장된 터미널의 셸이나 폴더를 바꾸는 도구가 없으므로, 남겨 두면 클라이언트가 설정을 고쳐 다시 만들 때 이름 중복 오류가 납니다. 함께 만든 그룹은 남습니다.
20. 명령의 줄 끝: macOS는 터미널 드라이버가 `\r`과 `\n` 모두에서 줄을 끝냅니다. ConPTY 안의 cmd와 Windows PowerShell은 `\r`에서만 줄을 끝내고, 줄 안의 `\n`은 버립니다(VM에서 확인). 그래서 그대로 보내면 두 가지 문제가 생깁니다.
    - `send_input`의 `"ls\n"`이 입력만 되고 실행되지 않습니다(Enter를 보내면 그때 실행).
    - `run_command`의 `"ec\nho x"`가 `echo x`로 실행됩니다. 위험 판정은 이 명령을 `ec`와 `ho x` 두 줄로 보므로, 판정한 명령과 실행되는 명령이 달라집니다(`"r\nm -rf /"` 같은 우회).

    그래서 Windows에서는 셸로 가는 명령 문자열의 `\r\n`과 `\n`을 `\r`로 바꿔 보냅니다(`ConsoleLineEnds`, 터미널이 붙여넣기에서 하는 변환과 같음). 대상은 `send_input`의 `text`, `run_command`, `broadcast_to_group`(`MCPToolRouter.LineFeedsAsEnter`), 터미널의 시작 명령(세션 관리자)입니다. 위험 판정, 승인 화면, 활동 기록에는 클라이언트가 보낸 문자열을 그대로 쓰므로, 셸은 판정한 줄을 따로따로 실행합니다. `key: "lf"`로 보낸 LF와 특수키 값은 바꾸지 않습니다(특수키는 등록한 값을 그대로 보내야 하고 위험 판정 대상도 아님).
21. 내보내기 경로: Windows가 경로로 만들 수 없는 `path`(잘못된 문자 등)는 `INVALID_PATH: '…' is not a usable file path.`로 거부합니다. macOS에는 이런 경우가 없습니다.
22. `ssh_port`: Swift `Int`는 64비트라서 `99999999999`도 그대로 범위 검사에서 거부됩니다. C# 모델의 포트는 32비트이므로 넘치는 값은 0으로 보고 같은 범위 오류(`INVALID_SSH_CONFIG: 'ssh_port' must be between 1 and 65535.`)를 냅니다.
23. 라우터 스레드: macOS 라우터는 메인 액터에서 돌고, 요청은 `await` 지점에서 섞일 수 있습니다. Windows 라우터도 요청이 겹칠 수 있다고 보고 입력 중인 줄 버퍼를 잠금으로 보호합니다. 다만 버퍼를 읽고 승인을 기다린 뒤 다시 쓰므로, 같은 세션에 `send_input`이 동시에 오면 섞이는 정도는 macOS와 같습니다. 위험 판정(`CommandRiskClassifier.Evaluate`, 최악의 경우 패턴 34개 × 형태 3개 × 250ms)은 `Task.Run`으로 UI 스레드 밖에서 부릅니다.
24. `read_focused_terminal`의 `working_directory`: 16에 따라 아직 항상 `null`입니다(세션 관리자의 `WorkingDirectory` 기본 구현).
25. `import_terminals`의 JSON 해석 오류: 앞부분(`Invalid terminal inventory JSON format: `)은 같고, 뒤에 붙는 설명은 macOS가 Foundation 문장(시스템 언어), Windows가 .NET 문장입니다.
26. 입력 중인 줄: 라우터는 `send_input`으로 보냈지만 아직 줄이 끝나지 않은 글자를 기억했다가 다음 입력과 합쳐 위험 판정합니다(명령을 여러 번에 나눠 보내는 우회를 막기 위함). macOS에는 이 추적에 빈틈이 있어, 아래 경우 셸이 실제로 실행하는 줄과 판정한 줄이 다릅니다. 모두 Windows 포트 테스트로 재현했고(macOS 코드도 같은 흐름), Windows는 고쳤습니다.
    - 거절: `"rm "` 다음 `"-rf X"`+Enter가 거절되면 macOS는 기억한 `"rm "`을 버립니다. 셸에는 `"rm "`이 남아 있으므로, 같은 `"-rf X"`+Enter를 다시 보내면 `"-rf X"`만 판정되고 셸은 `rm -rf X`를 실행합니다. Windows는 거절해도 기억한 줄을 유지합니다.
    - `run_command`와 `broadcast_to_group`: macOS는 기억한 줄을 보지 않습니다. Windows는 기억한 줄 뒤에 명령을 붙인 줄을 판정하고 승인 화면에도 보여 주며, 보낸 뒤 기억을 지웁니다. 브로드캐스트는 세션마다 줄이 다를 수 있어 서로 다른 줄을 모두 판정합니다.
    - 줄 끝: macOS는 글자에 줄 끝이 하나라도 있으면 기억을 모두 지웁니다(`"echo hi\rrm "`이면 `"rm "`도 잊음). `"\r\n"`은 한 글자로 보아 줄 끝으로 치지 않습니다. Windows는 마지막 `\r`/`\n` 뒤의 글자를 기억합니다.
    - 길이: macOS는 기억한 줄의 마지막 2048글자만 남깁니다. `"rm "` 뒤에 공백 3000개를 보내고 `"-rf X"`+Enter를 보내면 `rm`이 잘려 나간 줄이 판정됩니다. Windows는 줄 전체를 기억하고, 끝나지 않은 줄이 65,536글자(UTF-16)를 넘게 될 입력은 보내지 않고 오류로 돌려줍니다.
    - 키: macOS는 `ctrl+u`, `ctrl+d`도 줄을 지우는 키로 봅니다. cmd와 Windows PowerShell(PSReadLine 없이 확인)은 두 키를 줄에 글자로 넣을 뿐 줄을 지우지 않으므로(VM에서 확인), Windows는 `enter`, `return`, `ctrl+c`만 줄을 끝내는 키로 봅니다. `esc`도 두 셸에서 줄을 지우지만, 셸 밖 프로그램(SSH로 연결한 셸 등)에서는 그렇지 않으므로 넣지 않았습니다.

    셸이 이미 지운 글자를 기억하고 있으면 승인 요청이 늘 뿐 막을 명령이 빠지지는 않습니다. macOS도 같은 수정이 필요합니다.
27. HTTP `Origin` 확인: macOS는 Foundation `URLComponents`로 읽으므로 호스트의 퍼센트 인코딩을 풀고 전각 글자를 IDNA로 바꿉니다. 그래서 `http://%6Cocalhost`, `http://loc%41lhost`, `http://ｌocalhost`를 받습니다. Windows는 엄격한 ASCII 검사로 읽고 애매하면 거부합니다. 스킴은 `http`/`https`(대소문자 무관), `//` 필수, 권한 부분은 ASCII 영숫자와 `-._~!$&'()*+,;=:@%`만, 사용자 정보는 마지막 `@`까지(macOS와 같음), 포트는 숫자만(비어도 됨), 호스트는 글자 그대로 `127.0.0.1`이나 `localhost`(대소문자 무관)여야 합니다. 그 밖의 Origin 34개는 macOS와 같게 답합니다. `http://[::1]:5173` 같은 IPv6 Origin은 양쪽 모두 거부합니다. macOS는 `URLComponents.host`가 대괄호를 남겨(`[::1]`) `::1`과 비교하므로 늘 거부되며, 이는 Foundation 버전에 따라 달라질 수 있습니다. `Host`(대괄호 `[::1]` 허용)는 macOS와 같습니다.
28. HTTP 메서드 대문자 변환: Swift `uppercased()`는 전체 대소문자 매핑이라 `poﬆ`를 `POST`로 바꿉니다. Windows는 단순 매핑(`ToUpperInvariant`)이라 그런 메서드는 모르는 메서드(404/405)가 됩니다. ASCII가 아닌 메서드에서만 다릅니다.
29. HTTP 연결 처리:
    - `Stop`: macOS는 리스너와 스트림만 닫고, 아직 요청을 읽고 있는 연결은 15초 제한까지 계속 읽어 답합니다. Windows는 읽고 있는 연결도 답 없이 닫습니다. 라우터가 이미 처리 중인 요청은 양쪽 모두 끝까지 답합니다.
    - 스트림(`GET /mcp`): macOS는 클라이언트가 스트림을 닫아도 연결이 실패하기 전에는 알지 못해, 닫힌 스트림이 32개 제한의 자리를 차지할 수 있습니다. Windows는 끝까지 읽다가 닫히면 자리를 비웁니다.
    - 답을 보낸 뒤: macOS는 바로 연결을 닫으므로, 클라이언트가 아직 보내는 중이면(413 등) 연결이 리셋되어 답을 못 받을 수 있습니다. Windows는 보내는 쪽만 닫고 남은 입력을 최대 2초 읽어 버린 뒤 닫습니다.
    - 세션 id: macOS는 `initialize`에서 만든 `Mcp-Session-Id`를 집합에 넣고 `DELETE`에서 빼지만 읽지는 않습니다(지우지 않으면 계속 늘어남). Windows는 이 집합을 두지 않습니다. 응답은 같습니다.
30. 포트: macOS는 `NWListener`에 주소 재사용을 켭니다. Windows는 `ExclusiveAddressUse`로 다른 프로그램이 같은 포트를 함께 열지 못하게 합니다. 쓰는 중인 포트는 양쪽 모두 `Failed` 상태가 되며, Windows의 `Start`는 예외를 던지지 않습니다. 배타적 바인드는 이전 실행의 연결이 남아 있으면 실패할 수 있다고 문서에 적혀 있어 확인했습니다. 서버가 닫아 TIME_WAIT에 있는 연결, 답을 받고도 클라이언트가 닫지 않은 연결, 승인을 기다리는 연결이 있어도 같은 포트로 다시 시작됩니다(VM 관리자·일반 권한, Mac). 상태 알림(`StateChanged`)은 아무 스레드에서나 오므로 UI는 `Dispatcher`로 넘깁니다.
31. HTTP 요청 크기와 중첩: 한도(헤더 16 KiB, 본문 4 MiB, 합 4 MiB + 16 KiB 초과는 413)와 판정 순서는 같습니다. JSON 본문의 중첩은 양쪽 모두 512단계부터 400이지만, macOS는 아래와 같이 그보다 얕은 중첩에서 앱이 끝납니다. Windows는 512단계까지 읽고(`Utf8JsonReader`는 재귀하지 않고 `JSONValue`의 재귀는 512단계로 제한) 그 너머는 400입니다.
32. `mcp-auth.json`을 읽지 못할 때: macOS는 잠김이나 권한 오류도 파일이 없는 것으로 보고 새 토큰을 만들어 저장하므로, 이미 설정한 클라이언트가 모두 401을 받습니다. Windows는 다른 프로그램이 잡고 있는 파일을 공유 읽기로 다섯 번까지 다시 시도한 뒤 `IOException`(권한이면 `UnauthorizedAccessException`)을 호출한 쪽에 던집니다. 파일이 없거나 내용이 설정이 아니면(토큰이 문자열이 아님, 포트가 0~65535 정수가 아님 등, `auth-macos.json`의 15가지) macOS처럼 새 토큰을 만듭니다. 위치는 `%LOCALAPPDATA%\zdmcpterm\mcp-auth.json`(결정 4)이고, 이전 이름(`MCPTerm`) 폴더에서 옮겨 오는 처리는 Windows에 이전 버전이 없으므로 두지 않았습니다. `updatedAt`은 Foundation `Date`처럼 2001-01-01부터의 초(실수)로 쓰고, `DateTimeOffset` 범위 밖 값은 범위 끝으로 읽습니다.
33. stdio 클라이언트 설정의 도우미 경로: macOS는 경로를 그대로 넣습니다. Windows 경로에는 `\`가 있으므로 JSON 문자열로 이스케이프합니다(`\`, `"`, 제어 문자. `/`는 그대로). 그런 글자가 없는 경로는 macOS와 같은 문자열입니다(픽스처).
34. 라우터 호출 순서: macOS는 모든 요청을 메인 액터에서 처리하므로 라우터 호출은 `await`에서만 서로 끼어듭니다. Windows 서버는 라우터 호출을 하나씩만 실행하는 `TaskScheduler`에서 돌립니다(기본은 서버 전용 `ConcurrentExclusiveSchedulerPair`, 앱은 UI 스레드의 스케줄러를 넘김). 승인을 기다리는 동안에는 다른 요청에 답합니다. 라우터 안의 `ContinueWith`는 `TaskScheduler.Default`를 쓰고 `ConfigureAwait(false)`는 쓰지 않으므로 이 스케줄러를 벗어나지 않습니다.
35. 라우터 예외: macOS의 라우터 처리 함수는 예외를 던질 수 없습니다. C#에서는 프로그램 시작 실패나 파일 쓰기 실패 같은 예외가 빠져나올 수 있으므로, 서버가 이를 받아 `200`과 JSON-RPC 오류 `-32603` (`Internal error: <메시지>`)로 답합니다. 연결을 답 없이 닫지 않습니다.
36. Focus Context의 경로: macOS는 작업 폴더를 `/`로만 나눠 마지막 폴더를 제목에 붙입니다. Windows는 `\`로도 나눕니다(`C:\Users\me\src\api` → `api`). 연결된 작업 트리의 `.git` 파일(`gitdir: <경로>`)은 macOS가 첫 `\n` 줄만 읽고 `/`로 시작하는 경로만 절대 경로로 봅니다(CR LF로 끝나면 경로에 `\r`이 남아 브랜치를 읽지 못함). Windows는 CR LF도 받고 `C:/…`(Git for Windows가 쓰는 형태)와 `C:\…`도 절대 경로로 봅니다. 그 밖의 해석과 응답은 픽스처로 macOS와 같습니다.
37. 작업 폴더: macOS는 `proc_pidinfo`로 셸 프로세스의 현재 폴더를 읽습니다. Windows에는 그런 호출이 없어 셸 프로세스의 PEB에 있는 현재 폴더(`RTL_USER_PROCESS_PARAMETERS.CurrentDirectory`)를 읽습니다. cmd.exe의 `cd`는 이 값을 바꾸므로 따라가지만, PowerShell의 `Set-Location`은 PowerShell 안의 위치만 바꾸므로 PowerShell 세션은 시작한 폴더가 나옵니다. 32비트(WOW64) 프로그램은 읽지 않습니다(없음으로 답함). 셸이 OSC 7이나 OSC 9;9로 알려 주는 폴더(엔진의 `WorkingDirectoryUri`)를 먼저 쓸지는 GUI 세션 관리자에서 정합니다.
38. stdio 브리지(`zdmcpterm-mcp.exe`):
    - 표준 입출력은 콘솔 코드 페이지와 상관없이 UTF-8 바이트로 읽고 씁니다(`Console.ReadLine`/`WriteLine`은 코드 페이지를 따르므로 쓰지 않음. 코드 페이지로 쓰게 바꾸면 VM에서 테스트 2개가 실패). 줄은 `\n`으로 나누고 잘못된 UTF-8은 U+FFFD로 바꿉니다(Swift `readLine`과 같음). 표준 오류도 리디렉션되었으면 UTF-8입니다.
    - 인증 파일을 읽지 못하면(잠김, 권한) macOS는 파일이 없는 것으로 보지만, Windows는 이유를 표준 오류에 쓰고 저장된 토큰 없이 보냅니다(서버가 401로 답하면 JSON-RPC -32001).
    - 주소는 절대 URL이어야 합니다. macOS `URL(string:)`은 상대 주소도 받은 뒤 요청마다 실패하지만, Windows는 시작할 때 `invalid URL`을 쓰고 종료 코드 1로 끝냅니다.
    - 연결 실패 메시지는 `zdmcpterm.app` 대신 `zdmcpterm`이라고 쓰고, 뒷부분은 .NET 예외 메시지라 Windows 표시 언어로 나옵니다.
    - 프록시를 쓰지 않습니다(`UseProxy = false`). 시간 제한은 macOS와 같이 요청마다 120초, `focus-context`는 2초입니다.
    - Core를 참조하므로 출력 폴더에 ConPTY와 ghostty 파일도 복사됩니다. 패키징에서 정리합니다.
39. Focus Context 명령 찾기: macOS 클라이언트는 앱 `Info.plist`의 `FocusContextCommand` 키로 명령을 찾습니다. Windows에는 그에 해당하는 표준 위치가 없어 아직 정하지 않았습니다(패키징 단계). 명령(`zdmcpterm-mcp.exe focus-context`)과 요청·응답 형식은 같습니다.

1~3, 6, 8, 9의 줄 이음, 26, 29의 스트림 자리와 세션 id 집합, 32는 macOS 앱에도 있는 문제이므로 macOS 쪽에서도 고칠지 따로 정해야 합니다. macOS는 이 밖에도 다음 다섯 가지가 있습니다.
- `rm -r -f`처럼 플래그를 나눠 쓰면 놓칩니다(Swift에서 확인). Windows에서는 PowerShell 재귀 삭제 패턴(`rm … -r`)이 잡습니다.
- 사용자 정규식에 시간 제한이 없어, 오래 걸리는 패턴이 메인 스레드를 멈출 수 있습니다.
- `send_input`이 줄 끝을 알아보는 방법: 라우터는 `text`에 `\r`이나 `\n` 문자가 있으면 입력 중인 줄이 끝났다고 봅니다. Swift에서 `"\r\n"`은 문자 하나이고 `\r`도 `\n`도 아니므로, `"ls\r\n"`으로 끝낸 줄은 끝난 것으로 보지 않습니다(Swift에서 확인). 그래서 다음 `send_input`의 승인 화면과 위험 판정에 앞 줄이 붙어 나옵니다. Windows는 26에 따라 마지막 줄 끝 뒤의 글자만 기억합니다(`MCPToolRouterTests.ApprovalsSeeTheWholeLineTypedSoFar`).
- 깊게 중첩된 JSON 본문: HTTP 서버가 본문을 디스패치 큐 스레드에서 해석하는데 그 스택이 넘쳐 앱 전체가 끝납니다(Swift에서 확인: 디버그 빌드는 약 250단계부터, 릴리스 빌드는 300단계는 괜찮고 511단계에서 끝남. 메인 스레드에서는 511단계까지 읽고 512단계에서 오류). 유효한 토큰이 있어야 본문까지 가지만, 토큰을 요구하지 않는 설정에서는 로컬의 아무 프로그램이나 앱을 끝낼 수 있습니다. 픽스처에는 100단계만 고정했습니다.
- 재연결: 세션이 없는 프로필을 `wait_until_connected`로 재연결하면, 새 세션을 열고 그 세션이 아직 연결 중(SSH)이면 재시도 반복문이 프로그램을 한 번 더 시작합니다. Windows도 같게 두었습니다.

40. 같은 엔진에서 다시 시작: macOS는 끊긴 세션을 같은 Ghostty 화면에서 다시 시작하고, 새 셸은 커서가 있던 자리에 이어 씁니다(유닉스 pty는 바이트를 그대로 넘김). ConPTY는 새 콘솔이 빈 화면의 (0,0)에서 시작한다고 보고 자기 화면을 그리므로, 그대로 두면 이전 내용을 덮어씁니다(기본 ConPTY는 시작할 때 `\e[2J\e[H`도 보냄). Windows는 새 프로그램을 시작하기 전에 엔진에서 다음을 합니다.
    - 켜져 있을 때만 대체 화면(1049/1047/47)을 나갑니다. `\e[?1049l`은 저장한 커서를 되살리므로 끄는 순서가 중요합니다.
    - 모드를 되돌린 뒤 커서를 원래 자리로 돌려놓습니다. `\e[r`과 `\e[?6l`은 커서를 맨 위로 보냅니다.
    - 커서 아래를 지우고, 쓴 줄 수만큼 화면을 밀어 올려 이전 내용을 스크롤백으로 보낸 뒤 커서를 (0,0)에 둡니다.
    새 프로그램은 빈 화면에서 시작하고 이전 출력은 스크롤백에 남습니다. 번들·기본 ConPTY에서, 대체 화면을 쓴 프로그램과 안 쓴 프로그램 모두 VM에서 확인했습니다.
41. 끝난 프로그램의 모드: macOS는 프로그램이 끝나도 화면 모드를 그대로 둡니다(대체 화면, 마우스 보고, bracketed paste가 켜진 채 남을 수 있음). Windows는 종료 안내를 쓰기 전에 엔진의 모드를 되돌립니다: 대체 화면, 마우스 보고, bracketed paste, 포커스 보고, 커서 키 모드, 숨긴 커서, 글자 속성, 스크롤 영역. 전체 화면 프로그램이 비정상 종료해도 안내가 주 화면에 남습니다(엔진 테스트로 확인). 창은 끝난 세션에서도 휠로 스크롤백을 넘깁니다. 실제 휠로는 아직 확인하지 않았습니다(아래 "남은 수동 확인").
42. 종료 안내 문구: macOS 문자열은 ⌘R을 안내하므로 Windows는 `pty.notice.disconnected_windows`(Ctrl+Shift+R)를 씁니다. 문자열 표는 공용이라 키를 하나 더했습니다(522개).
43. 시작 실패: macOS는 프로그램을 시작하지 못해도 상태가 `running`/`connecting`으로 남습니다. Windows는 `disconnected`(종료 코드 없음)로 두고 `FailedToStart`를 던집니다. 세션 관리자는 새로 만든 세션이면 지웁니다.
44. 스레드: macOS 세션 객체는 `@MainActor`입니다. Windows의 `SessionManager`와 `TerminalSessionController`는 만든 스레드(UI 스레드)에 속하고, 모든 공개 멤버가 릴리스 빌드에서도 호출 스레드를 확인해 다른 스레드에서 부르면 `InvalidOperationException`을 던집니다(`ThreadAffinity`).
    - 출력은 macOS처럼 읽기 스레드에서 바로 출력 버퍼와 엔진에 넣습니다. 상태 변경은 UI 스레드의 `SynchronizationContext`로 넘기고, 넘긴 작업이 돌 때 수명 토큰을 다시 확인합니다.
    - 종료 안내는 읽기 스레드가 끝난 뒤에 쓰므로 언제나 모든 출력 뒤에 옵니다.
    - 비동기 작업(시작 명령, 재연결, `run_command`)은 `ThreadAffinity.Run`으로 시작해 UI 스레드의 컨텍스트를 잡게 합니다. WPF 창은 `Application.Run`이 디스패처 컨텍스트를 설치하기 전에 만들어지므로, 거기서 시작한 평범한 `await`는 스레드 풀로 돌아가 스레드 확인에 걸리고 조용히 버려졌습니다(스파이크 창의 시작 명령이 입력되지 않는 것으로 VM에서 발견).
    - 세션을 닫으면 `Disposing` 이벤트로 뷰가 렌더 상태를 먼저 놓고, 그 뒤 엔진을 정리합니다. 정리된 엔진을 쓰면 관리되는 `ObjectDisposedException`이 납니다.
45. 코디네이터: macOS `AppCoordinator`의 탭·창·그룹·터미널 부분을 옮겼습니다. 탭 기록은 플랫폼 중립인 `WorkspaceTabs`로 나누고, `AppCoordinator`는 세션 관리자의 스레드에 속합니다(44).
    - 화면 갱신: macOS는 `@Published` 값이 바뀔 때마다 갱신합니다. Windows는 바깥 작업 하나가 끝날 때 바뀐 것이 있으면 `Changed`를 한 번 내고, 포커스 요청은 그 뒤 `FocusRequested`로 냅니다(macOS의 `DispatchQueue.main.async { focusInWindow() }` 대응). 뷰가 포커스를 받아 알린 것(`SessionFocused`)은 포커스를 다시 요청하지 않습니다.
    - 그룹 삭제를 저장소가 거부하면 macOS는 `try?`로 넘기고 그 그룹의 탭을 지우고 선택을 옮깁니다. Windows는 오류를 알림(`AlertMessage`)으로 보이고 탭과 선택을 그대로 둡니다. 그룹이 둘 이상일 때 거부되는 경우는 이미 사라진 그룹뿐입니다(테스트는 코디네이터를 거치지 않고 지운 그룹으로 확인).
    - 세션 열기 오류는 macOS처럼 알림으로 보입니다. 다만 Windows는 프로그램을 시작하지 못한 것도 오류로 던지므로(43) 알림이 뜨고, macOS는 이 경우 오류가 없어 알림도 없습니다.
    - 저장소는 바꾼 스레드에서 `InventoryImported`를 내므로, 다른 스레드에서 온 가져오기 알림은 UI 스레드로 넘겨 처리합니다.
46. 창(6c):
    - 단축키: ⌘는 Ctrl+Shift로 바꿔 Ctrl·Alt 조합은 터미널 프로그램에 남깁니다. 새 로컬 탭 Ctrl+Shift+T(⌘⇧T), 창 닫기 Ctrl+Shift+W(⌘W), 재연결 Ctrl+Shift+R(⌘R), 오른쪽 분할 Ctrl+Shift+D(⌘D), 아래 분할 Ctrl+Alt+Shift+D(⌘⇧D), 다음·이전 창 Ctrl+Shift+]·[(⌘⌥]·[), 화면 지우기 Ctrl+Shift+K(⌘K). 탭은 Windows 관례를 따릅니다: 다음·이전 탭 Ctrl+Tab·Ctrl+Shift+Tab(⌘⇧]·[), 탭 번호 Ctrl+Alt+1~9(⌘1~9; Ctrl+Shift+숫자는 입력 언어 전환에 쓰일 수 있음). 이 둘이 Ctrl 조합을 터미널에 남긴다는 원칙의 예외입니다. Ctrl+PageUp·PageDown은 Vim처럼 이 키로 탭을 바꾸는 프로그램에 남깁니다. AltGr(Ctrl+Alt)로 글자를 치는 배열에서는 그 키를 단축키로 보지 않습니다. Ctrl+Shift+C·V는 복사·붙여넣기용으로 비워 둡니다. 새 터미널 시트(⌘T)와 그 밖의 메뉴는 해당 단계에서 정합니다.
    - 공용 문자열의 macOS 키 표기(`⌘D`, `⌘⇧D`, `⌘W`, `⌘R`)는 창에서 위 Windows 키로 바꿔 보입니다. 아직 없는 기능을 말하는 문장(종료 배너의 "⌘C로 복사")은 보이지 않습니다.
    - 사이드바가 들어오기 전(6e)까지 탭 바의 `+`와 빈 화면의 버튼은 새 터미널 시트 대신 새 로컬 탭을 열었습니다. 6e부터는 49를 보세요.
    - 분할선은 끌기를 마칠 때 비율을 모델에 넣습니다(macOS는 끄는 동안 계속). 끄는 동안에도 창 크기는 바로 바뀝니다.
    - 상태 점은 깜빡이지 않습니다(macOS는 연결 중·승인 대기에 깜빡임). 탭의 SSH/로컬 아이콘은 없습니다.
    - 알림(`AlertMessage`)은 모달 `MessageBox`로 보이고 닫으면 지웁니다.
    - 한글 조합 중 창·탭을 바꾸는 단축키를 누르면 조합 중인 글자는 원래 창의 입력으로 확정됩니다(VM에서 확인).
    - 키보드 포커스: 모델이 정한 세션(새 창, 닫힌 창 뒤의 창)으로 옮기거나, 창 안에 포커스가 아무 데도 없을 때만 포커스 세션에 줍니다. 창의 다른 컨트롤(메뉴, 이후 단계의 승인 카드와 입력란)에 있는 포커스는 가져오지 않습니다. 세션의 제목·상태 변경은 탭 바와 창 제목만 다시 그리고 포커스는 건드리지 않습니다. 탭 메뉴가 열려 있는 동안에는 탭 바를 다시 만들지 않고 메뉴가 닫힐 때 만듭니다.
    - 첫 터미널을 시작하지 못하면(`--shell nosuch.exe`) 다른 터미널처럼 코디네이터의 알림으로 보이고 창은 남습니다. 6a에서는 오류 상자 뒤 종료 코드 1로 끝났습니다.
47. 화면 지우기(Ctrl+Shift+K, macOS ⌘K): Ctrl+L(FF)을 보내고 출력 버퍼를 비웁니다. macOS는 2026-12-10부터 Ghostty의 `clear_screen`으로 터미널이 스크롤백과 커서 위 줄을 직접 지우고 프로그램에는 아무것도 보내지 않습니다(iTerm2 방식). PowerShell 7은 줄 편집기(PSReadLine)가 콘솔 호스트를 거쳐 지우므로 창 크기를 바꿔도 지운 내용이 돌아오지 않고 다음 줄이 맨 위에서 시작합니다(VM 테스트). cmd에는 이 키가 없어 화면이 지워지지 않고 입력 줄에 `^L`이 들어갑니다. 줄 맨 앞의 `^L`은 명령 실행에 영향이 없었습니다(VM 확인). PSReadLine 없이 도는 Windows PowerShell도 같습니다. 번들 ConPTY의 `ConptyClearPseudoConsole`(Windows Terminal의 방식: 터미널이 먼저 지우고 콘솔 호스트 버퍼도 지움)을 시험했으나 쓰지 않았습니다. cmd의 줄 편집기가 지우기 전 커서 위치를 계속 써서 이어 친 글자가 옛 줄 위치에 찍혔습니다(VM 테스트, 1초 기다려도 같음). PSReadLine도 자기 위치를 따로 기억하므로 같은 문제가 생길 수 있습니다.
48. MCP 화면(6d):
    - 알림: macOS는 승인 요청이 오면 시스템 알림(설정에서 끔)을 보내고 Dock 아이콘을 튀깁니다. Windows는 창이 뒤에 있을 때 작업 표시줄 버튼을 창이 앞으로 올 때까지 깜빡입니다(`FlashWindowEx`). 토스트 알림은 앱 ID가 필요해 패키징 단계로 미뤘고, 설정 창에 알림 스위치와 "알림 테스트" 버튼이 없습니다. `notifyOnApproval`은 파일에 남지만 쓰지 않습니다.
    - 승인 카드: macOS처럼 키보드로 답하지 않고 포커스를 가져가지 않습니다(버튼은 포커스를 받지 않음). 카드가 떠 있어도 키는 터미널로 갑니다(VM 확인). 명령 미리보기는 마우스로 선택해 복사할 수 있고, 카드가 사라지면 포커스는 터미널로 돌아갑니다. VM 점검은 UI Automation으로 버튼을 누릅니다(자동화 id `approval-<요청 id 앞 8자리>-reject|always|once|duration|until-quit|minutes-<분>`; `--trace-ui` 로그가 같은 id로 카드를 기록).
    - 토큰 파일: 작업 공간 파일 옆의 `mcp-auth.json`입니다. 기본 작업 공간이면 32의 기본 위치와 같고, `--store`로 다른 작업 공간을 쓰면 함께 옮겨 시험 실행이 실제 토큰을 건드리지 않습니다. 읽지 못하면 서버를 켜지 않고 상태를 오류로 둔 채 파일 경로와 원인을 알립니다(32). 다시 시작하면 다시 읽습니다.
    - 앱 종료: 창이 닫히기 전(`Closing`)에 서버를 먼저 멈추고, 승인을 기다리던 요청은 "zdmcpterm이 종료되어 승인 요청이 취소되었습니다."로 거절해 클라이언트가 시간 초과까지 기다리지 않게 한 뒤 세션을 닫습니다. 라우터는 이 답을 UI 스레드에서 쓰는데, `Closed` 때는 앱이 이미 종료를 요청해 UI 스레드가 더 돌지 않습니다. 그래서 `Closing`에서 서버의 연결이 모두 닫힐 때까지(최대 2초) 디스패처를 돌립니다. 그 사이의 두 번째 닫기(Alt+F4)는 취소하고 첫 닫기가 창을 닫습니다. 승인을 기다리던 요청은 바로 답을 받습니다(VM 점검). 2초가 지나도 끝나지 않은 호출(출력을 기다리는 긴 `run_command` 등)은 연결이 끊깁니다. macOS는 앱이 끝나며 연결이 끊깁니다. 공용 문자열 표에 키 2개를 더했습니다(`approval.app_closing_windows`, `mcp.auth_unreadable_windows`, 524개).
    - 단축키: 활동 로그 Ctrl+Alt+Shift+M(⌘⇧M), MCP 설정 Ctrl+Alt+Shift+,(⌘⌥,). ⌘ 말고 ⇧·⌥가 더 붙은 macOS 단축키는 아래 분할처럼 Ctrl+Alt+Shift로 옮겼습니다.
    - 대기 수: 활동 로그 버튼의 숫자는 macOS처럼 MCP 요청만 셉니다. 특수키 카드는 들어왔지만 슬롯을 정하는 화면이 6f이므로 창에서의 확인은 6f에서 합니다(코디네이터 테스트는 6d에서 실제 HTTP로 확인).
    - stdio 설정의 도우미 경로는 앱 옆의 `zdmcpterm-mcp.exe`입니다(33). 패키징에서 함께 배포하며, 개발 빌드에는 아직 그 자리에 없습니다.
    - 설정 창은 Windows 기본 모양의 모달 창입니다. 포트는 1024 이상만 받고(macOS와 같음), 모드와 토큰 요구는 바꾸는 즉시, 나머지는 정책 저장이나 완료로 저장합니다. 저장에 실패하면 알립니다.

49. 사이드바와 편집 창(6e):
    - 단축키: 새 터미널(편집 창) Ctrl+Shift+N(⌘T. Ctrl+Shift+T는 이미 새 로컬 탭 ⌘⇧T), 새 그룹 Ctrl+Alt+Shift+G(⌘⇧G), 보이는 그룹을 위·아래로 Ctrl+Alt+Shift+Up·Down(⌘⌥↑·↓), 사이드바 보이기·숨기기 Ctrl+Alt+Shift+S(macOS는 단축키 없이 도구 막대의 사이드바 버튼만 있음. Windows는 탭 바 왼쪽에 같은 버튼). 검색 입력란에 포커스가 있어도 창 단축키가 먼저 처리됩니다(macOS 메뉴 단축키와 같음, VM 확인). 공용 문자열의 `⌘T`, `⌘⌥↑`, `⌘⌥↓`도 위 키로 바꿔 보입니다.
    - 탭 바의 `+`는 macOS 도구 막대의 `+`처럼 보이는 그룹에 새 터미널 편집 창을 엽니다. 빈 화면에는 모두 열기(그룹에 터미널이 있을 때), 새 터미널, 새 로컬 탭 버튼이 있습니다.
    - 편집 창은 macOS 시트 대신 모달 창이며 한 번에 하나만 뜹니다. 닫으면 키보드 포커스가 터미널로 돌아갑니다(VM 확인). Windows 컨트롤이 더 커서 높이는 터미널 660, 그룹 530입니다(macOS 610, 470; 이 높이에서 로컬 터미널과 그룹 편집 창은 스크롤되지 않음, VM 스크린숏). 작업 표시줄에 없는 모달 창이 최소화되면 주 창이 비활성인 채 남으므로 최소화·최대화 버튼을 없앴고, 작은 화면을 위해 크기 조절은 남겼습니다.
    - 삭제: 행·그룹 메뉴의 삭제는 macOS처럼 확인 없이 바로 합니다. 터미널을 지우면 그 세션이 닫히고, 그룹을 지우면 그 터미널은 첫 번째 다른 그룹으로 옮겨집니다.
    - 셸 칸: macOS는 새 터미널의 셸 칸을 `$SHELL`로 채워 저장합니다. Windows는 비워 두고 자리 표시로 기본 셸(PATH의 `pwsh.exe`, 없으면 Windows PowerShell)을 보입니다. 비운 채 저장하면 `localShell`이 없고 시작할 때마다 기본 셸을 고르므로, 나중에 pwsh를 설치하면 그것을 씁니다.
    - 저장: 편집은 저장하는 순간의 터미널·그룹을 다시 읽고 편집 창이 보이는 칸만 바꿉니다. 편집 창이 열린 동안 끌어서 바꾼 순서(`sortOrder`), `colorTag`, 그룹 접힘이 남습니다. macOS는 열 때의 값으로 덮습니다. 그 사이 터미널이나 그룹이 지워졌으면 오류를 창 안에 보이고 창은 열린 채 둡니다. 포트 칸은 Swift `Int(text) ?? 22`처럼 읽고, 추가 인자는 유니코드 공백(`White_Space`)으로 나눕니다.
    - 검색: 이름, 부제(셸·대상), SSH 호스트를 소문자로 바꿔 글자(그래핌) 단위로 찾습니다. 그룹 이름이 맞으면 그 그룹의 터미널을 모두 보입니다. 한글 조합으로 친 글자도 입력란에서 거르고 터미널로는 가지 않습니다(VM 확인).
    - 끌기: 행을 다른 행의 위·아래 절반에 놓으면 그 앞·뒤로, 그룹 머리글에 놓으면 그 그룹 끝으로, 머리글을 다른 머리글에 놓으면 그 앞으로 옮깁니다. 누른 뒤 포인터가 사이드바 어디에서든 시스템 끌기 거리만큼 움직이면 끌기가 시작됩니다. 빠르게 움직여 누른 요소를 벗어나도 마찬가지입니다(처음에는 누른 요소 위의 움직임만 보아 빠른 끌기가 시작되지 않았음, VM 점검에서 발견). 터미널을 다른 그룹으로 옮기면 탭도 따라가고 선택된 그룹은 그대로입니다(macOS와 같음).
    - 메뉴가 열려 있거나 끄는 동안에는 사이드바를 다시 그리지 않고 끝난 뒤 그립니다. 머리글의 위·아래·`+` 버튼은 마우스가 올라가 있거나 선택된 그룹에만 보입니다(macOS와 같음).
    - 아이콘: SF Symbols 대신 Segoe Fluent Icons 글자를 쓰고, 없으면 Segoe MDL2 Assets를 씁니다. `cpu` 그룹 아이콘과 임시 허가 표시의 시계는 Fluent에만 있어, Windows 10(MDL2만 있음)에서는 빈 칸으로 보일 수 있습니다(확인하지 않음). 모르는 아이콘 이름은 폴더로 보입니다.
    - 6f로 미룬 것: 가져오기·내보내기·초기화 메뉴와 그 단축키(⌘⇧E·O·I), SSH 설정 가져오기, 그룹 내보내기, 빈 화면의 가져오기 버튼. 그룹 머리글의 브로드캐스트 버튼은 6f-1에서 들어왔습니다(50).

50. 그룹 브로드캐스트(6f-1):
    - 동작은 macOS `AppCoordinator`의 브로드캐스트를 따릅니다.
      - 후보는 대상 그룹에서 실행 중인 세션이 있는 터미널입니다. 바의 칩으로 뺀 터미널을 빼고 나머지가 받습니다.
      - 명령은 앞뒤 공백을 다듬고 Enter를 붙여, 고른 터미널의 실행 중인 세션마다 보냅니다. 같은 터미널의 세션이 여럿이면 각각 받습니다. 명령이 비었거나 받을 터미널이 없으면 보내지 않고 입력란도 그대로 둡니다. 명령 안의 줄바꿈은 MCP `broadcast_to_group`처럼 Enter로 바꿔 보냅니다(9). macOS는 끝에 `\r`만 붙이지만, 한 줄 입력란이라 보통 줄바꿈이 없습니다.
      - 실시간 키는 세 조건이 모두 맞을 때 미러링합니다: 바가 보이고, 스위치가 켜져 있고, 입력한 세션의 터미널이 고른 터미널에 듭니다. 그 입력은 고른 터미널의 다른 실행 중인 세션에 갑니다. 같은 터미널의 다른 세션도 받습니다. 미러링한 바이트는 원시 입력으로 보내므로 다시 미러링되지 않습니다.
      - 대상 다시 정하기
        - 사이드바에서 그룹을 고르면, 실시간 키가 꺼져 있을 때만 바가 그 그룹을 따르고 칩을 되돌립니다.
        - 그룹 머리글의 버튼과 메뉴는 실시간 키가 켜져 있어도 대상을 바꾸고 칩을 되돌립니다.
        - 바의 그룹 선택 상자로 바꾸면 칩은 그대로 둡니다.
        - 터미널을 열어 보이는 그룹이 바뀌어도 대상은 따르지 않습니다.
        - 대상 그룹을 지우면 대상은 남지만 보낼 곳이 없습니다(선택 상자가 빔).
      - 도구 막대 버튼, 단축키, 닫기 버튼으로 바를 숨기면 실시간 키도 꺼집니다. 배너의 중지는 실시간 키만 끄고 바는 둡니다.
    - 미러링하는 입력은 사용자가 터미널 화면에 친 키와 IME가 확정한 글자(`SendUserInput`)뿐입니다. 포커스 보고, 마우스 보고, 엔진이 질의에 답한 응답, MCP 입력, 브로드캐스트 명령, 시작 명령, 화면 지우기의 Ctrl+L은 미러링하지 않습니다. macOS는 터미널 뷰가 pty에 쓰는 것을 모두 미러링하므로 다음이 다릅니다.
      - 전체 화면 프로그램에서 휠이 보내는 화살표 키: macOS는 미러링하고 Windows는 하지 않습니다. 사용자 동작이지만, 받는 세션의 화면 상태와 상관없이 화살표가 가기 때문입니다. 화면에서 보이는 차이입니다.
      - 질의 응답: macOS는 이것도 미러링합니다(코드 판독 기준, 재현하지 않음). libghostty-spm의 `InMemoryTerminalSession`은 응답을 `write` 클로저로 보내고, 그 클로저에서는 응답을 가려낼 수 없다고 문서에 적혀 있습니다. 그래서 다른 세션에는 그 프로그램이 묻지 않은 응답이 입력으로 들어갑니다. 포커스·마우스 보고는 2026-12-11부터 macOS도 미러링하지 않습니다. 한 번의 write가 보고로만 이루어져 있으면 건너뜁니다(`TerminalGeneratedInput`).
      - 붙여넣기는 Windows에 아직 없습니다(9절 3). 붙이게 되면 macOS처럼 미러링되도록 `SendUserInput`으로 보냅니다. 마우스 보고(2026-12-11)는 원시 입력(`SendRaw`)으로 보냅니다.
    - 화면
      - 바는 터미널 아래, 배너는 터미널 위에 있고 둘 다 활동 로그 서랍 옆입니다(macOS와 같음).
      - macOS 도구 막대의 브로드캐스트 버튼은 MCP 버튼 왼쪽에 두었습니다(6f-2부터 툴바 줄, 51). 바가 보이는 동안 주황색입니다.
      - 그룹 머리글에는 위·아래·`+` 옆에 버튼이, 그룹 메뉴에는 "브로드캐스트..."가 있습니다.
      - 단축키는 46·49의 규칙에 따라 Ctrl+Alt+Shift+B(⌘⇧B)입니다. 공용 문자열의 `⌘⇧B`도 이 키로 바꿔 보입니다.
      - 바의 버튼, 칩, 스위치와 배너의 중지는 포커스를 가져가지 않습니다(macOS 버튼과 같음). 그래서 실시간 키를 켜고 끄는 동안에도 터미널이 키를 계속 받습니다. 명령 입력란의 Enter는 전송입니다.
      - 바는 창의 조정과 세션·저장소 변경 때마다 다시 맞춥니다. 이때 입력란은 다시 만들지 않고, 그룹 선택 상자의 항목은 그룹이 바뀔 때만 다시 만듭니다.
    - 시험
      - Core(`GroupBroadcastTests`)는 실제 cmd 세션의 화면에서 셉니다. `echo T^X`가 실행되면 `TX` 줄이 하나 생기므로, 그 줄 수가 실행 횟수입니다. 받지 말아야 할 세션은, 그 세션에만 보낸 다음 명령이 실행된 것을 본 뒤에 확인합니다.
      - 변이 다섯 개가 모두 테스트에서 실패했습니다: 입력한 세션의 터미널이 대상인지 확인하지 않음, 입력한 세션에도 보냄, 칩을 무시함, 바를 숨겨도 실시간 키가 남음, 실시간 키 중의 그룹 선택이 대상을 바꿈.
      - 창은 VM 점검의 broadcast 섹션으로 확인합니다.
51. 특수키(6f-2):
    - 동작은 macOS `AppCoordinator`의 `triggerSpecialKey`와 `presentSpecialKeysSheet`를 따릅니다.
      - 비어 있는 슬롯의 버튼이나 단축키는 그 슬롯을 앞에 둔 특수키 창을 엽니다.
      - 포커스 세션이 없거나 그 세션이 끝났으면 알림(`special_keys.no_active_session_alert`, 슬롯 번호와 이름)만 띄웁니다.
      - 그 밖에는 값을 포커스 세션에 원시 입력(`SendRaw`)으로 보내고, 그 세션에 키보드 포커스를 줍니다. 툴바의 버튼은 0.85초 동안 체크 표시로 바뀝니다. macOS처럼 세션 관리자의 입력으로 보내므로 실시간 키 브로드캐스트가 미러링하지 않습니다(50). 비밀값이 다른 세션으로 가지 않습니다.
      - 값과 MCP 키 허가는 메모리에만 있습니다(`SpecialKeyStore`, macOS와 같음). 작업 공간 파일에는 쓰지 않습니다.
      - 저장소는 값을 바꾼 스레드에서 알립니다. MCP 요청을 처리하며 바뀐 것(허가, 1회 허가 사용, 지난 허가 정리)은 다른 스레드에서 오므로, 코디네이터가 UI 스레드로 넘겨 `SpecialKeysChanged`를 냅니다. UI 스레드에서 바뀐 것은 바로 냅니다. 허가가 끝나는 시각에는 저장소가 알리지 않으므로, 툴바는 10초, 창은 5초마다 다시 봅니다.
    - 화면
      - 툴바 줄: macOS 창 도구 막대의 버튼(사이드바 버튼, 특수키, 브로드캐스트, 활동 로그, MCP)은 6f-2부터 탭 바 위의 줄에 있습니다. 전에는 탭 바 오른쪽에 있었는데, 특수키가 더해지자 탭 바가 좁아져 점검의 탭 끌기 단계(창 1650×1000 px)에서 탭 둘과 셋째 탭의 일부만 보였고 셋째 탭을 끌 수 없었습니다. 그때 탭 바는 스크롤바를 숨긴 가로 스크롤이었고 휠도 듣지 않아서, 가려진 탭은 Ctrl+Tab이나 사이드바로 고를 수는 있어도 보거나 클릭할 수 없었습니다(아래 좁은 창에서 고침). macOS도 도구 막대와 탭 바는 다른 줄입니다. 버튼을 제목 표시줄에 두는 방법(WindowChrome)은 높이를 쓰지 않지만 이 단계에서는 하지 않았습니다.
      - 좁은 창
        - 창의 최소 크기는 960×620 DIP이고, 처음 크기도 같습니다. macOS는 같은 값을 창 내용의 최소 크기로 둡니다(`ZDMCPTermApp.swift`). 여기서는 테두리와 제목 표시줄을 포함한 창 크기입니다.
        - 탭 바: 넘치는 탭은 스크롤바 없이 가로로 스크롤됩니다. 탭 위에서 휠을 돌리면 한 칸에 48 DIP씩 움직이고, 몸 쪽으로 돌리면 오른쪽으로 갑니다. 선택된 탭이나 탭 순서가 바뀌면 배치가 끝난 뒤 선택된 탭이 보이게 스크롤합니다. 제목이나 상태만 바뀌면 휠로 옮긴 자리를 그대로 둡니다. macOS 탭 바(가로 `ScrollView`)는 선택된 탭으로 스크롤하지 않습니다.
        - 툴바 줄: 가장 작은 창에 사이드바를 가장 넓게(360) 두면, 8자 별칭 셋과 허가 표시, 대기 수가 다 있을 때 줄이 넘칩니다(VM에서 확인). 그럴 때만 슬롯 버튼이 별칭 대신 `K1`~`K3`를 보이고, 별칭은 툴팁에 남습니다. 별칭은 들어갈 자리보다 4 DIP 넘게 남아야 돌아옵니다. 별칭을 넣은 폭은 버튼을 바꾸지 않고 셈합니다(별칭이 보일 때는 측정값, `K1`일 때는 별칭 글자의 폭). macOS 창 도구 막대(NSToolbar)는 자리가 모자라면 항목을 `»` 메뉴로 옮기는데, 여기서는 모든 버튼을 제자리에서 누를 수 있게 글자만 줄였습니다. 창 로그에는 `special keys compact on`/`off`로 남습니다.
      - 특수키는 툴바 줄의 오른쪽, 브로드캐스트 버튼 왼쪽에 있습니다(macOS `specialKeysToolbarGroup`).
        - 슬롯 버튼 셋: 별칭은 8자까지 보이고, 별칭이 없으면 `K1`처럼 보입니다. 값이 있으면 강조되고, MCP 키 허가 중이면 초록 점이 붙습니다. 시간 허가가 있으면 10초마다 다시 봅니다.
        - 오른쪽 클릭 메뉴: 터미널에 입력, 편집…, MCP 키 허가 취소, 지우기(macOS `contextMenu`).
        - 특수키 창 버튼은 MCP 키 요청이 기다리는 동안 남색이 되고 대기 수를 보입니다.
        - 버튼은 포커스를 가져가지 않습니다. 터미널이 키를 계속 받습니다.
      - 특수키 창은 macOS 시트 대신 메인 창이 소유한 모달 창이고, 편집 창과 같은 밝은 모양입니다.
        - 칸(별칭, 값, Enter 자동 전송)은 저장할 때 반영합니다. MCP 키 허가 버튼과 "현재 터미널에 입력"은 그 슬롯의 칸을 먼저 저장합니다(macOS와 같음).
        - 슬롯 지우기, 전체 비우기, 허가 취소는 바로 반영합니다. 값을 바꾸지 않고 저장하면 허가가 남습니다.
        - "현재 터미널에 입력"은 macOS처럼 값이 있고 포커스 세션이 있으면 켜집니다. 그 세션이 끝났으면 누를 때 알림이 뜹니다. 알림은 특수키 창 위에 뜹니다(떠 있는 활성 소유 창을 주인으로 삼음).
      - 단축키는 46·49의 규칙에 따라 Ctrl+Alt+Shift+1~3(⌘⌥1~3)과 Ctrl+Alt+Shift+K(⌘⌥K)입니다. 공용 문자열의 ⌘⌥ 표기도 이 키로 바꿔 보입니다.
      - 창 로그(`--trace-ui`)에는 슬롯의 상태와 별칭만 남깁니다. 값과 그 길이는 남기지 않습니다.
    - 시험
      - Core(`SpecialKeyTriggerTests`)는 브로드캐스트처럼 실제 cmd 세션의 화면에서 셉니다(50). 변이 다섯 개가 모두 테스트에서 실패했습니다: 원시 입력 대신 사용자 입력으로 보냄(미러링됨), 모든 세션에 보냄, 끝난 세션에도 보냄, 빈 슬롯이 창을 열지 않음, 다른 스레드의 변경을 UI 스레드로 넘기지 않음.
      - 창은 VM 점검의 special-keys 섹션으로 확인합니다. 누출 검사는 값이 제목이 되지 않는 가짜 토큰을 Enter 없이 입력합니다. 그 토큰을 MCP `read_terminal_screen`으로 읽으면 `[REDACTED_SPECIAL_KEY_#3]`로 가려져 있어야 하고, KeyDriver의 로그와 그 실행 폴더의 모든 파일(작업 공간, 토큰, 창 로그)에 없어야 합니다. 같은 검색이 그 폴더에 있는 표식(MKSK1)은 찾는 것으로, 찾지 못한 결과가 의미 있음을 확인합니다.
      - KeyDriver의 `set:` 단계는 로그에 값을 남기지 않습니다. 그래도 값은 KeyDriver를 데스크톱 세션에서 띄우는 예약 작업의 인자(`-EncodedCommand`)와 KeyDriver의 명령줄에는 들어갑니다. 예약 작업은 실행이 끝나면 지웁니다. 점검이 쓰는 값은 가짜 토큰입니다.
      - KeyDriver는 대상 창을 `Process.MainWindowHandle` 대신 작업 표시줄의 규칙(보이고, 소유자가 없고, 도구 창이 아님)으로 고릅니다. 새 툴바 버튼 위에 마우스 포인터가 머물면 WPF 툴팁 창이 떠 있는데, `MainWindowHandle`이 그 창을 돌려주어 키와 `size:` 단계가 툴팁으로 갔습니다.
      - 좁은 창은 VM 점검의 main 섹션(탭 바)과 special-keys 섹션(툴바 줄)으로 확인합니다. 탭 바 점검은 고치기 전 앱에서 실패하는 것을 먼저 봤습니다.
      - KeyDriver에 `wheel:id=칸수` 단계를 더했습니다(요소 가운데에서 휠, 음수는 몸 쪽). 클릭과 같은 확인(요소가 그 지점에 보이고, 전경 창과 그 지점의 창이 대상 프로세스의 것)을 거칩니다. 키 단계는 대상 창이 비활성일 때(그 창의 모달 창이 열려 있음)도 멈춥니다. 그때는 사용자도 대상 창에 입력할 수 없습니다.

52. 테마와 글꼴(6f-3):
    - 테마 목록은 macOS 앱이 쓰는 libghostty-spm `GhosttyTheme`(Package.resolved의 리비전)의 Swift 소스에서 `scripts/windows-generate-themes.py`가 만든 `Resources/ghostty-themes.json`입니다(485개, macOS 목록과 같은 순서). Core에 포함 리소스로 들어가고, 원본(iTerm2-Color-Schemes)의 MIT 라이선스 `ghostty-themes-LICENSE.txt`를 출력 폴더에 같이 둡니다. 리비전이 바뀌면 스크립트를 다시 돌립니다.
    - 이름 찾기는 macOS `resolveThemeDefinition`과 같습니다: 정확한 이름, 대소문자 무시, "Catppuccin Mocha", 첫 테마.
    - 적용은 libghostty-vt의 전경·배경·커서 색과 256색 팔레트(기본 팔레트 위에 테마의 0~15)입니다. 이미 화면에 있는 글자도 새 색으로 다시 그려집니다(Core 테스트). `backgroundOpacity`는 쓰지 않습니다(WPF 창 투명도는 하지 않음). 선택 색은 아직 그리는 쪽에서 쓰지 않습니다.
    - 글꼴: 작업 공간의 `appearance.fontFamily`(비어 있으면 기본 Cascadia Mono 계열)와 `fontSize`(9~32)를 씁니다. 명령줄의 `--font`/글꼴 크기 옵션이 있으면 그것이 앞섭니다. 기본 크기는 macOS와 같은 13이고, 위 7의 측정은 14 DIP로 한 것입니다.
    - 모양 창은 macOS 테마 시트(560×560) 대신 메인 창이 소유한 모달 창입니다: 언어, 글꼴 이름과 크기(9~28, 적용 버튼·Enter·슬라이더를 놓을 때), 즐겨찾기(macOS `popularThemes` 중 목록에 있는 것), 검색과 목록. 테마와 언어는 고르는 즉시 반영합니다. 부제(`theme.subtitle`)는 Metal GPU를 말하므로 쓰지 않습니다. 툴바 줄의 모양 버튼은 MCP와 브로드캐스트 버튼 사이에 있습니다.
    - 언어는 저장하고 이후 만드는 글자(이 창, 메뉴, 알림, 편집 창)에 반영합니다. 메인 창의 툴바·사이드바·탭 바는 앱을 다시 띄울 때 바뀝니다.
    - 단축키(46·49의 규칙): Ctrl+Shift+=(⌘+), Ctrl+Shift+-(⌘-), Ctrl+Alt+Shift+0(⌘0, 13으로), Ctrl+Alt+Shift+T(⌘⌥T, 모양 창). ⌘0은 Ctrl+Shift+0이 입력 언어 전환에 잡힐 수 있어 Ctrl+Alt+Shift+0으로 했습니다.
    - 시험: Core(`TerminalThemeTests`, `AppearanceCommandTests`)와 VM 점검의 `appearance` 섹션(Ctrl+Alt+Shift+T → 검색해 Dracula → 그려진 배경색 → 작업 공간 파일 → 크기 단축키 넷 → 표식 → Alt+F4 → 같은 작업 공간으로 다시 띄우면 Dracula). KeyDriver에 키 이름 `plus`(=), `minus`(-)를 더했습니다. 새 작업 공간의 글꼴 이름은 macOS 기본값 `SF Mono`로 저장되고, Windows에 없으므로 `FontSet`이 Cascadia Mono 계열로 대신합니다(창 로그에는 저장된 이름이 남음). 2026-12-08 실행: 이전 항목을 합쳐 221개 모두 통과(appearance 섹션 16개). Core는 VM 일반 권한 589개 중 587 통과 / 2 건너뜀(심볼릭 링크).

53. 설치 파일(MSI):
    - `scripts/windows-vm.sh package`가 VM에서 앱과 stdio 브리지를 self-contained Release로 같은 폴더에 publish하고(win-x64, win-arm64), WiX Toolset 5.0.2(MIT, VM에 `dotnet tool install --global wix --version 5.0.2`)로 아키텍처마다 MSI를 만들어 `windows/dist/`(git 제외)로 가져옵니다.
    - 설치 정의는 `windows/installer/Package.wxs`입니다: 컴퓨터 전체 설치(`C:\Program Files\zdmcpterm`, UAC), 설치·MCP 설정 안내(`windows/installer/MCP_SETUP.ko.md`, 설치 폴더에 복사), 시작 메뉴 바로가기 둘(앱, 안내를 메모장으로: Windows에는 기본 .md 앱이 없음. 이름은 MSI 표의 코드 페이지 1252 때문에 영문), 프로그램 추가/제거 등록, 새 버전이 이전 버전을 대체(MajorUpgrade, UpgradeCode는 바꾸지 않음). 사용자 데이터(`%LOCALAPPDATA%\zdmcpterm`)는 제거해도 남습니다.
    - 출력 폴더에 저장소 LICENSE와 libghostty-vt 라이선스를 넣습니다(publish는 Core의 라이선스 파일을 `Resources\`에만 복사).
    - 서명하지 않습니다. Focus Context 명령 위치(39)는 아직 정하지 않았습니다.
    - 확인(2026-12-08, VM): 두 MSI 모두 조용한 설치 → 파일 265·267개, 바로가기, 등록 → 설치된 앱 실행(셸 입력, MCP 서버) → 설치된 `zdmcpterm-mcp.exe`로 `initialize`와 `list_terminals`(arm64) → 제거 뒤 폴더와 바로가기가 남지 않음. x64는 ARM VM의 x64 에뮬레이션에서 확인했습니다.
54. `zd-copy-id`(Windows용 ssh-copy-id):
    - Windows에는 `ssh-copy-id`가 없고, OpenSSH의 것은 서버에서 sh 명령을 실행하므로 Windows 서버에는 쓸 수 없습니다. 그래서 Go로 만든 단일 exe(`windows/tools/zd-copy-id`, 외부 의존성 없음, 약 2MB)를 MSI의 `bin`에 넣고 `bin`만 시스템 PATH에 추가합니다(앱 폴더의 런타임 DLL은 PATH에 넣지 않음). VM에 Go가 없어 `package`가 Mac에서 win-x64·win-arm64로 교차 컴파일합니다.
    - 접속은 시스템 `ssh`(Windows는 `System32\OpenSSH\ssh.exe`)로 하므로 비밀번호·호스트 키 확인·`~/.ssh/config`·`-o`·`-J`는 ssh가 처리합니다. 한 번 로그인해서 `powershell -NoProfile -NonInteractive -EncodedCommand <스크립트> || sh`를 실행하고 설치 스크립트를 stdin으로 보냅니다. 이 명령줄에는 따옴표·리디렉션이 없어 cmd.exe, PowerShell 7, sh·bash·zsh·tcsh·fish가 같게 읽습니다. Windows에서는 PowerShell 쪽이, Unix에서는 powershell이 없어 sh가 같은 stdin을 실행합니다. 서버 셸이 Windows PowerShell 5.1이라 `||`를 거부하면 PowerShell 쪽만 다시 보냅니다(로그인 한 번 더).
    - Windows 서버: Administrators 그룹이고 sshd_config에 기본 `Match Group administrators`가 있으면 `C:\ProgramData\ssh\administrators_authorized_keys`에 넣고 권한을 Administrators·SYSTEM만으로 맞춥니다(언어와 무관하게 SID로). 그 밖에는 `%USERPROFILE%\.ssh\authorized_keys`입니다. stdin은 UTF-8로 읽어 한글 주석도 그대로 들어갑니다. Unix 서버는 ssh-copy-id와 같습니다(`~/.ssh` 700, `authorized_keys` 600, 마지막 줄바꿈 보충, restorecon).
    - 이미 있는 키(키 본문 비교)는 다시 넣지 않습니다. 개인 키가 있으면 설치 전후에 그 키만으로 로그인해 봅니다. `ssh -G`로 푼 호스트·사용자·포트·점프·known_hosts를 `-F none`과 함께 써서, 설정 파일의 `IdentityFile`(`Host *` 포함)이 다른 키로 로그인해 확인을 속이지 않게 합니다. 설치 전에 되면 건너뛰고(`-f`로 강제), 설치 뒤에 안 되면 경고만 합니다(키는 들어갔고, 암호 걸린 키에 에이전트가 없으면 늘 그렇기 때문).
    - 같은 버전의 MSI를 다시 설치하면 두 번째 제품으로 나란히 설치되던 것을 `AllowSameVersionUpgrades`로 대체하게 했습니다(빌드마다 ProductCode가 새로 생김).
    - 확인(2026-12-09): Go 단위 테스트(명령줄 문자, 인코딩 왕복, POSIX 스크립트를 임시 HOME에서 두 번 실행, 셸 sh·bash·zsh·tcsh로 `-c` 실행).
55. 파일 드롭과 원격 업로드(macOS 1d8152b·ff1dd96의 포팅):
    - 터미널에 Explorer의 파일을 놓으면 로컬 터미널은 경로를 그 셸에 맞게 인용해 붙여 넣습니다(`DroppedPaths`: cmd는 공백·`&()[]{}^=;!'+,`~%`가 있으면 큰따옴표, PowerShell은 작은따옴표, Git Bash·WSL 같은 POSIX 셸은 `'\''`). 붙여넣기이므로 bracketed paste 모드(2004)가 켜져 있으면 감싸고, 제어 문자는 지웁니다.
    - SSH 터미널은 메뉴로 "업로드"와 "로컬 경로 붙여넣기"(POSIX 인용)를 고릅니다. 업로드 창은 macOS 시트와 같습니다: 원격 셸이 OSC 7로 알린 현재 폴더, 없으면 그 프로필에 마지막으로 쓴 폴더(`remote-upload.json`, 작업 공간 파일 옆), 없으면 `~/zdmcpterm-uploads`. 준비 명령(macOS와 같은 스크립트, 테스트가 해시로 고정)이 폴더를 만들고 겹치지 않는 이름(`notes-1.txt`)을 고른 뒤, `scp -p`(폴더는 `-r`)로 파일마다 복사합니다. 끝나면 원격 경로를 입력, 복사, 둘 다, 안 함 중 고른 대로 합니다(macOS와 같은 원시 값).
    - macOS와 다른 점: Windows OpenSSH(9.5p2)에는 `ControlMaster`가 없어("getsockname failed: Not a socket") 터미널의 로그인을 같이 쓰지 못합니다. 업로드는 `BatchMode=yes`·`ConnectTimeout=10`으로 따로 로그인하므로 키나 ssh-agent만 됩니다. 비밀번호만 받는 서버는 OpenSSH의 메시지("Permission denied")로 실패하고, 창이 zd-copy-id로 키를 넣으라고 알립니다. `scp`는 터미널이 쓰는 `ssh`와 같은 폴더에서 찾습니다.
    - OSC 7은 번들·기본 ConPTY를 모두 그대로 지나갑니다(`ARemoteWorkingDirectoryReportReachesTheEngine`, 두 ConPTY로). 그래서 위 5의 "셸 통합 cwd(37)"는 원격 셸에서는 이미 됩니다.
    - 겪은 함정: VM의 sshd 세션에서 띄운 프로세스는 stdin을 파이프로 줘도 `ssh`가 읽지 못해 준비 명령이 멈춥니다(PowerShell과 cmd 파이프 모두). 데스크톱 세션에서는 됩니다. 앱은 데스크톱 세션에서 돌므로, 실제 서버를 쓰는 테스트는 `vm-desktop` 경로(예약 작업)로 돌립니다.
    - KeyDriver의 `dropfiles:id=경로|경로` 단계: KeyDriver의 STA 스레드에서 OLE 드래그(`DragDrop.DoDragDrop`, FileDrop)를 시작하고, 버튼은 누르지 않습니다(앱 창 위에서 누르면 앱이 마우스를 잡아 드래그가 끝나지 않음). 버튼이 없으면 드래그 루프에 마우스 메시지가 오지 않으므로, 포인터를 옮길 때마다 드래그 스레드의 메시지 전용 창(OLE의 드래그 창, `EnumThreadWindows`에는 안 나옴)과 스레드 큐에 `WM_MOUSEMOVE`를 넣어 깨웁니다. 이 메시지의 좌표를 루프가 쓰므로 현재 포인터 위치를 넣어야 합니다. 처음에 0,0을 넣었을 때 파일이 화면 왼쪽 위의 바탕화면에 복사됐습니다(지웠음). 그래서 놓기 직전에 포인터 아래 창이 대상 프로세스의 것인지 확인하고, 아니면 취소합니다.
    - 시험: Core(`RemoteFileUploadTests`: 준비 스크립트를 임시 HOME의 `/bin/sh`로 실행, 출력 해석, 인자, 인용, OSC 7 주소 해석, 실제 서버로 업로드와 키 거부, ConPTY의 OSC 7). 실제 서버 테스트는 `ZD_E2E_SSH_HOST`(·`ZD_E2E_SSH_PORT`)가 있을 때만 돕니다. VM 점검의 `upload` 섹션은 `ZD_UPLOAD_HOST`(·`ZD_UPLOAD_PORT`)가 있을 때만 돕니다: 로컬 드롭(cmd 인용) → SSH 프로필 → OSC 7 → 드롭 → 메뉴 → 창이 셸 폴더로 시작 → 업로드(입력) → 붙은 줄을 `printf '[%s]\n'`로 실행해 셸이 경로 둘로 나누는지 → 서버의 파일 내용 → 다시 업로드하면 `-1` 이름 → 취소 → 로컬 경로 붙여넣기. 확인(2026-12-10)에는 사용자 서버 대신 Mac에 띄운 임시 sshd(키 로그인만)를 썼습니다. Explorer에서 손으로 끄는 드롭은 확인하지 않았습니다. Mac의 exe → VM의 임시 표준 계정(비밀번호, `SSH_ASKPASS`): 추가 → 다시 실행하면 이미 됨 → `-f`면 이미 있음, 그 키만으로 로그인, 한글 주석 보존. Mac → VM의 관리자 계정(키 로그인): `administrators_authorized_keys`와 권한, 기존 키 접속 유지. VM의 zdmcpterm 터미널(cmd)에서 Windows exe → 표준 계정: 출력을 파일로 돌려도 비밀번호를 콘솔에서 묻고 받음. MSI 설치 → `bin\zd-copy-id.exe`, 새 세션의 `where`로 찾음 → 제거 뒤 PATH에서 빠짐. Linux 서버는 셸 단위 테스트로만 확인했습니다(실제 sshd는 아님). 같은 버전 대체는 VM에 사용자가 설치한 앱이 있어 설치로는 확인하지 않았습니다.
56. 명령 완료 판정과 셸 통합(`ShellIntegration`, `ShellActivity`, `CommandRunner`, `ConsoleProgram`):
    - Windows에는 macOS의 `tcgetpgrp`처럼 터미널의 포그라운드 프로세스를 알려 주는 것이 없습니다. 그래서 명령이 끝났는지(`completed`)와 실행 중인지(`busy`)는 OSC 133 표식으로만 판정하고, 표식이 없는 세션은 둘 다 `null`입니다.
    - PowerShell(5.1, 7): `-NoExit -Command`로 프로필이 끝난 뒤 `PSConsoleHostReadLine`을 감쌉니다. 들어갈 때 `D;<코드>`, 줄을 읽은 뒤 `C`를 보냅니다. PSReadLine이 없거나 제한된 언어 모드면 `prompt`를 감싸고 `C`는 보내지 않습니다.
    - cmd: 환경 변수 `PROMPT`에 표식을 넣습니다(사용자의 값이 있으면 그 앞뒤로). cmd는 명령 시작을 알릴 방법이 없어, 프롬프트 끝 표식에 붙인 전용 옵션 `zdmcpterm=line`을 보고 그다음 줄바꿈을 명령 시작으로 셉니다. cmd 프롬프트에는 `ERRORLEVEL`을 넣을 수 없어 `command_exit_code`는 항상 `null`입니다.
    - Git Bash: macOS의 bash와 같은 `PROMPT_COMMAND`와 `PS0`. `wsl.exe`와 System32의 `bash.exe`에는 넣지 않습니다(`completed: null`).
    - `A`(프롬프트 시작) 표식은 보내지 않습니다. 엔진이 이 표식에서 새 줄을 시작하는데 ConPTY는 그것을 몰라 둘의 커서 위치가 어긋납니다.
    - `foreground_process`는 실행 중일 때만 Toolhelp로 셸의 가장 새로운 자식 프로세스를 찾습니다. 이름은 `.exe` 없이, 프로세스 목록에 적힌 대소문자 그대로입니다(예: `PING`).
    - 확인(2026-12-12, VM): cmd, PowerShell 7, PowerShell 5.1(PSReadLine 있음/없음)을 번들·기본 ConPTY로. VM에 Git Bash가 없어 Git Bash는 시험하지 못했습니다(테스트 2개 건너뜀).

### 알려진 차이 (고치지 않음)

- 정수: Swift `Int`는 64비트, C# 모델은 `int`(32비트)입니다. `sortOrder` 등에 ±2³¹을 넘는 값이 있는 파일은 Windows에서 읽지 못합니다. 앱이 그런 값을 쓰지 않습니다.
- 기본값이 있는 설정 키(`securityPolicy`, `appearance`의 항목)에 `null`이 있으면 Swift는 기본값을 쓰고 C#은 파일 읽기에 실패합니다. 두 앱 모두 `null`을 쓰지 않으므로(값이 없으면 키를 생략) 손으로 고친 파일에서만 생깁니다.
- 기본(inbox) ConPTY의 출력: 번들 ConPTY를 시작하지 못해 기본 ConPTY로 돌아가면, cmd 출력의 줄바꿈이 커서 위치 지정(`\e[4;1H` 같은 CUP)으로 바뀌어 오므로 이스케이프를 지운 출력(`read_terminal_output`, `run_command`의 `output`, 창 없는 관리자의 화면)에서 출력과 다음 프롬프트가 한 줄로 붙습니다(VM에서 확인). 번들 ConPTY는 줄바꿈을 씁니다. GUI 세션 관리자(`SessionManager`)는 macOS 앱처럼 엔진이 그린 화면에서 `read_terminal_screen`을 읽으므로 화면에서는 줄이 나뉩니다(VM에서 확인). 출력 쪽(`read_terminal_output`, `run_command`의 `output`)은 그대로입니다.
- 정규식 문법(ICU와 .NET, 33개 구문을 양쪽에서 실행해 비교):
  - .NET이 거부하는 ICU 문법은 위 6에 따라 "일치"로 처리됩니다. 소유 수량자(`a++`), `\h`, `\R`, `\Q…\E`, `\x{41}`, `\p{Alphabetic}`, `\N{…}`, `(?w)`, `\X`가 해당합니다. macOS에서 이런 차단 패턴을 쓴 `workspace.json`을 Windows에서 열면 모든 MCP 명령이 막히고 사유에 그 패턴이 나옵니다.
  - 양쪽 모두 받지만 뜻이 다른 것: `[[:alpha:]]`(.NET에서는 POSIX 문자 클래스가 아님), `(?i)straße`가 `STRASSE`와 일치(ICU만), `[a-z-[aeiou]]`(.NET은 차집합), `\0101`(ICU는 8진수), `a{,3}`(ICU는 오류, .NET은 글자 그대로), `.`이 `\r`·U+2028과 일치(.NET만, 일치가 늘어나는 쪽). 줄 끝 처리 차이는 위 9로 맞췄습니다.

## 9. 다음 단계

1. Core 포팅은 5단계까지 끝났습니다. MCP 서버는 3단계의 Windows 위험 패턴이 들어간 뒤에만 열 수 있습니다. UI에서 지킬 것:
   - `MCPHTTPServer`에는 UI 스레드의 스케줄러(`TaskScheduler.FromCurrentSynchronizationContext()`)를 넘기고, 승인 결정(`ApproveOnce`/`Reject`)도 UI 스레드에서 합니다(34). `StateChanged`는 `Dispatcher`로 넘깁니다(30). `MCPAuthStore.LoadOrCreate`가 던지는 예외는 서버를 켜지 않고 사용자에게 알립니다(32). 창에서는 `MCPCoordinator`(6d)가 이를 지킵니다.
   - 승인 시간 초과는 타이머 스레드에서 `ApprovalResolved`와 `Changed`를 냅니다. 처리기가 WPF 객체를 직접 건드리면 예외가 처리되지 않아 앱이 끝나므로, 처리기는 `Dispatcher`로 넘겨야 합니다.
   - `Evaluate`에는 전체 시간 제한이 없습니다. 라우터는 `Task.Run`으로 부르고(23), UI에서 직접 부를 때도 UI 스레드 밖에서 부릅니다.
   - GUI 세션 관리자(6a)는 UI 스레드에서 만들고 UI 스레드에서만 부릅니다(44). 코디네이터(6b)는 같은 스레드에서 만들고, 창은 `Changed`에서 탭과 분할 창을 다시 그리고 `FocusRequested`에서 그 세션의 뷰에 키보드 포커스를 줍니다. `UserKeystroke`(브로드캐스트 입력)는 코디네이터가 받습니다(6f-1, 50).
   - MCP 클라이언트 설정에 넣는 `command`는 설치된 `zdmcpterm-mcp.exe`의 경로입니다(33). 브리지를 앱과 함께 배포하는 위치와 Focus Context 명령을 찾는 방법(39)은 패키징에서 정합니다.
2. UI 셸: 탭과 분할 창은 6c, MCP 화면과 승인 카드는 6d, 사이드바와 편집 창은 6e, 그룹 브로드캐스트는 6f-1, 특수키는 6f-2에서 들어왔습니다. 테마와 글꼴은 6f-3에서 들어왔습니다. 백업과 6e에서 미룬 메뉴(6f-4)가 남았습니다. 분할 창 여러 개를 한 화면에 띄울 때 렌더링을 다시 측정합니다.
3. 터미널 표면 보강: 선택과 복사, 스크롤백 탐색 UI, 붙여넣기(bracketed paste). 마우스 보고는 2026-12-11에 들어왔습니다.
   - 프로그램이 마우스 추적(9, 1000, 1002, 1003)을 켜면 뷰가 누름·뗌·이동·휠을 libghostty-vt의 마우스 인코더(`ghostty_mouse_encoder_*`)로 그 프로그램이 고른 형식(X10, UTF-8, SGR, URxvt, SGR-Pixels)에 맞춰 보냅니다. Claude Code의 fullscreen 렌더러(`"tui": "fullscreen"`)는 1000·1002·1003·1006을 켜고, 클릭한 선택지를 고릅니다.
   - 누르는 동안 마우스를 잡아 창 밖에서 놓아도 뗌이 가고, 위치는 격자 안으로 맞춥니다. 휠은 추적 중이면 칸(120)마다 버튼 64·65 보고로, 아니면 전과 같이(대체 화면은 화살표, 주 화면은 스크롤백) 동작합니다.
   - 커서 위치의 IME 입력 상자는 클릭을 받지 않습니다(`IsHitTestVisible = false`). 그 자리를 눌러도 뷰가 받아 보고합니다.
   - 번들 ConPTY(OpenConsole)는 모드 요청을 엔진까지 넘기고, VT 입력 모드인 콘솔 프로그램에 SGR 보고를 그대로 넘깁니다(VM UI 점검 `mouse` 섹션: 클릭 → `\e[<0;46;16M`·`m`, 휠 → 65). Windows용 Claude Code에서 직접 클릭해 본 것은 아닙니다.
4. 실제 Windows 하드웨어(4K 전체 화면)에서 렌더 스레드 비용 측정 → 글리프 아틀라스 렌더러로 바꿀지 결정(7절).
5. Windows 전용 기능(셸 통합 cwd(37), Focus Context 명령 찾기(39), 승인 요청 토스트 알림(48)), 패키징.
6. 업로드의 연결 재사용(55) 다시 확인: Win32-OpenSSH에는 `ControlMaster`가 없습니다. 요청 이슈 [#405](https://github.com/PowerShell/Win32-OpenSSH/issues/405)·[#1328](https://github.com/PowerShell/Win32-OpenSSH/issues/1328)은 2016·2019년부터 Backlog이고, 메인테이너의 일정 언급은 없습니다. 외부 기여자의 구현 [openssh-portable PR #863](https://github.com/PowerShell/openssh-portable/pull/863)(named pipe와 핸들 전달로 대신함)이 열려 있습니다(2026-12-10 기준 병합 안 됨, 메인테이너 리뷰 없음). 병합되어 Win32-OpenSSH 릴리스와 Windows 기본 OpenSSH에 들어가면, 사용자의 `ssh -V`나 시험 연결로 지원을 판별해 macOS처럼 터미널의 로그인을 재사용하게 바꿉니다. 그 전에 비밀번호·OTP 서버가 필요해지면 열린 터미널 세션으로 보내는 방식(원격에서 받는 명령 + base64)을 검토합니다.
