# zdmcpterm 아키텍처 및 엔지니어링 결정 문서

[English](ARCHITECTURE_AND_DECISIONS.md) · **한국어**

이 문서는 `libghostty` Metal GPU 렌더링, OpenSSH 그룹 워크스페이스, 그리고 Human-in-the-Loop MCP 서버를 결합한 네이티브 macOS 터미널 **`zdmcpterm`** 의 기술 스택 선정 근거, 모듈 구조, 보안 불변성(Invariants) 및 핵심 구현 방식을 기록합니다.

---

## 1. 설계 목표

1. **화면 공유 원칙 (Shared-Glass Visibility)**: 사람과 AI 에이전트가 숨겨진 백그라운드 프로세스가 아닌 **동일한 가시적 터미널 화면**을 공유합니다.
2. **순수 macOS 네이티브 품질**: Electron/WebView 없이 Metal GPU 렌더링, CoreText 폰트, 한글 두벌식 IME 및 낮은 메모리 점유율을 달성합니다.
3. **100% 순정 OpenSSH 호환**: `~/.ssh/config`(`Include` 포함), `ProxyJump`, `ssh-agent`, macOS 키체인, `ControlMaster`, 하드웨어 보안키(FIDO2/YubiKey)를 별도 재설정 없이 그대로 지원합니다.
4. **정밀한 다중 세션(`1:N`) 라우팅**: 전역 고유 프로필 이름(`unique_name`)과 분할 패인별 고유 `session_id` 격리로 에이전트의 패인 오입력을 원천 방지합니다.
5. **다계층 보안 통제 & 무노출 비밀키 주입**: `광역 × 그룹 × 터미널` 3계층 승인 정책, 장시간 작업용 사전 승인, 그리고 디스크·LLM에 절대 노출되지 않는 인메모리 특수키(`1`~`3`)를 분리 운용합니다.
6. **재부팅 복원력**: 원격 리눅스 설치·커널 업그레이드 중 재부팅이 발생해도 동일 `session_id`와 분할 패인을 유지한 채 자동 재접속(`reconnect_terminal`)합니다.

---

## 2. 터미널 엔진 및 스택 선정 근거

| 후보 | 라이선스 | 데스크톱 스택 | 터미널 엔진 | SSH 계층 | 평가 요약 |
| :--- | :---: | :--- | :--- | :--- | :--- |
| `Tabby` / `Electerm` | MIT | Electron + Web | `xterm.js` | `ssh2` | 확장은 빠르나 메모리 점유가 크고 네이티브 입력감이 부족함 |
| `WaveTerm` | Apache-2.0 | Electron + Go | `xterm.js` | Go / OpenSSH | 풍부한 위젯 기능을 갖추었으나 런타임이 무거움 |
| `MobaXTauri` | MIT | Tauri v2 + Rust | `xterm.js` | `russh` | Electron보다 가볍지만 WebView 렌더링·한글 IME 한계 존재 |
| `SwiftTerm` | MIT | Native Swift | `SwiftTerm` (CPU) | 외부 연동 | 순수 Swift 빌드가 장점이나 CPU 렌더링 위주 |
| **`GhosttyKit` (`libghostty`)** | **MIT** | **Native Swift + Metal** | **`libghostty` (Zig + Metal)** | **POSIX PTY + `/usr/bin/ssh`** | **Metal GPU 가속, 480+ 내장 테마, `InMemoryTerminalSession` 화면 스냅샷 API 동시 제공** |

- **`libghostty` 채택**: `InMemoryTerminalSession`을 통해 Metal GPU 뷰 렌더링과 MCP `read_terminal_screen`용 2D 화면 텍스트 추출(`readViewportText()`)을 동시에 해결했습니다. 사전 빌드된 `GhosttyKit.xcframework`(`Lakr233/libghostty-spm`)를 사용해 기여자가 별도 Zig 설치 없이 `swift build`만으로 빌드할 수 있습니다.
- **시스템 `/usr/bin/ssh` + POSIX 제어 터미널(`forkpty`)**: 별도 SSH 라이브러리 대신 제어 터미널 안에서 `/usr/bin/ssh`를 직접 구동해 `~/.ssh/config`, `ProxyJump`, 키체인, MFA 호환성을 100% 확보했습니다.
- **이중 MCP 전송 계층**: 앱 내부는 Apple `Network.framework`(`NWListener`) 기반 루프백 전용(`127.0.0.1:24580/mcp`) Streamable HTTP 서버로 단일화하고, Claude Desktop 등 stdio 전용 클라이언트는 경량 브릿지 바이너리(`zdmcpterm-mcp`)로 연결합니다.

---

## 3. 모듈 및 타깃 구조

`Package.swift`는 `swift-tools-version: 6.2` 및 **Swift 6 엄격 동시성(`swiftLanguageModes: [.v6]`)** 기준으로 구성되어 있습니다.

| 타깃 | 유형 | 주요 의존성 | 역할 |
| :--- | :--- | :--- | :--- |
| `CPTYHelper` | C 라이브러리 | Darwin (`util.h`, `sys/ioctl.h`) | Swift에서 제한된 `forkpty()`, `TIOCSWINSZ`, 시그널, `waitpid` 시스템 콜 래핑 |
| `ZDMCPTermCore` | Swift 라이브러리 | `CPTYHelper`, `Network`, `Security` | 도메인 모델, `WorkspaceStore`, SSH 설정 파서, PTY 프로세스, 링 버퍼, 위험도 분류기, 일반/특수키 승인 매니저, `MCPToolRouter`(16개 도구), `MCPHTTPServer`, `L10n` 리소스 번들 |
| `ZDMCPTermApp` | macOS 앱 (`zdmcpterm`) | `ZDMCPTermCore`, `GhosttyTerminal`, `GhosttyTheme` | SwiftUI + AppKit 메인 윈도우, 그룹 사이드바, 분할 패인 트리, 승인 오버레이, 설정 시트 |
| `zdmcpterm-mcp` | CLI 실행 파일 | `ZDMCPTermCore` | 무상태 NDJSON `stdio` ↔ 루프백 Streamable HTTP 브릿지 |
| `ZDMCPTermCoreTests` | 테스트 타깃 | `ZDMCPTermCore` | 단위 테스트, 실제 `/bin/sh` PTY, 보안·특수키 격리, 다국어 포맷 검증, HTTP/stdio 통합 테스트 |

---

## 4. 핵심 서브시스템 구현

### 4.1 POSIX PTY 파이프라인 & 분할 패인 뷰 수명주기
- `POSIXPTYProcess`가 마스터 FD 출력을 논블로킹으로 읽어 `OutputRingBuffer`(단조 시퀀스 기반 증분 읽기용)와 `InMemoryTerminalSession.receive(_:)`(Ghostty 화면 그리드·Metal 렌더링용) 양쪽으로 전달합니다.
- `SessionManager`가 `sessionId` 단위로 `GhosttySessionController`와 AppKit 터미널 뷰를 소유하므로, 그룹을 전환하거나 분할 비율을 조절해도 SSH 세션과 스크롤백이 끊어지지 않습니다.
- `ZDMCPTermTerminalView`는 물리 ANSI 키코드 기반으로 `⌘C`, `⌘V`, `⌘A`를 처리하여 한글 두벌식 입력 상태에서도 단축키가 항상 동작합니다.

### 4.2 `1:N` 분할 세션 식별 (`unique_name` vs `session_id`)
- 하나의 프로필(`prod-db-1`)에 여러 독립 탭·분할 패인이 열려 있을 때 `unique_name`만으로 쓰기 명령을 호출하면 활성 `session_id` 목록과 함께 모호성 오류를 반환하여 패인 간 오입력을 방지합니다.

### 4.3 3계층 보안 정책 (`광역 × 그룹 × 터미널`)
1. **강제 차단 계층**: 터미널/그룹이 `읽기 전용(Read-Only)`이면 모든 입력·실행·특수키 주입이 즉시 차단되며 그룹 브로드캐스트 대상에서도 자동 제외됩니다. `blockedPatterns` 정규식은 `자동 허용` 모드에서도 항상 차단됩니다.
2. **개별/그룹 우선순위**: `항상 확인(Always Ask)`은 전역 자동 허용보다 우선하며, `항상 허용(Always Allow)` 또는 유효한 임시 승인 시간 내에는 반복 팝업 없이 통과합니다.
3. **전역 스마트(Smart) 모드**: 원격 SSH 쓰기, 그룹 브로드캐스트, 12종 이상의 위험 명령 패턴 및 사용자 지정 패턴 감지 시 `CheckedContinuation`으로 요청을 일시 정지하고 앱 내 승인 카드를 표시합니다.

### 4.4 인메모리 전용 특수키(1~3) & 승인 게이트 완전 분리
- `SpecialKeyStore`는 슬롯 `1`~`3`의 비밀값을 프로세스 메모리에만 보관하며, 디스크 저장(`Codable` 미구현), MCP 응답 노출, 활동 로그 기록을 원천 배제합니다.
- `SpecialKeyApprovalManager`는 일반 `MCPApprovalManager`와 완전히 분리되어 있어, 전역/터미널 MCP 정책이 `자동 허용`이더라도 특수키 사용 시에는 별도의 슬롯별 허가(**1회**, **시간제 `5분`~`8시간`**, **종료 시까지**)를 거쳐야 합니다. 슬롯 값을 수정하거나 비우면 해당 슬롯의 허가가 즉시 취소됩니다.
- 장시간 무인 자동화 시작 전 `request_terminal_approval`과 `request_special_key_approval`로 사전 승인을 먼저 획득할 수 있습니다.

### 4.5 제자리 재접속(`reconnect_terminal`) & SSH 상태 판별
- 원격 재부팅(`exit 255`) 등으로 끊어진 세션을 동일한 `session_id`와 패인 위치에서 재연결하고 `wait_until_connected` 폴링을 수행합니다.
- `SSHConnectionStateDetector`가 접속 배너와 실제 원격 셸 진입을 구분해 LED 상태(점멸 vs 고정)를 갱신하며, 대화형 프롬프트(`password`, `passphrase`, `host_key_verification`, `otp`) 또는 치명적 오류(`host_key_changed`, `permission_denied`, `could_not_resolve_hostname`) 감지 시 불필요한 재시도를 즉시 중단합니다.

### 4.6 명령 완료 판정 & 셸 통합
- `run_command`는 OSC 133 표식(`C` 명령 시작, `D;<코드>` 명령 끝)으로 명령이 끝났는지와 종료 코드를 압니다. `ShellIntegration`은 사용자의 시작 파일을 바꾸지 않고 로컬 셸이 표식을 보내게 합니다. zsh는 사용자의 값을 되돌려 놓는 `.zshenv`가 든 `ZDOTDIR`로, bash와 sh는 `PROMPT_COMMAND`와 `PS0`로 합니다. Windows는 PowerShell의 줄 읽기 함수, cmd의 `PROMPT`, Git Bash의 `PROMPT_COMMAND`/`PS0`를 씁니다.
- `ShellActivityTracker`가 원시 출력에서 표식을 따라가고, `CommandRunner`(앱 세션과 창 없는 세션이 함께 씀)가 언제 돌아갈지 정합니다. 표식이 없는 Mac 로컬 세션은 터미널의 포그라운드 프로세스 그룹(`tcgetpgrp`)으로 판정합니다.
- **모르는 것은 모른다고 알립니다**: SSH에서는 원격 셸에 아무것도 넣지 않으므로, 표식을 보내지 않는 호스트는 출력이 멈추면 `completed: null`로 돌아옵니다. 이때 기다리는 방법은 `wait_for`입니다.
- **실행 중인 세션은 기본으로 거절합니다**(`TERMINAL_BUSY`). 실행 중인 프로그램에 친 명령은 그 프로그램의 입력이 되기 때문입니다. 필요하면 `allow_busy`로 명시합니다.
- **`screen_tail`은 요청할 때만 돌려줍니다.** 화면에는 호출자가 요청하지 않은 이전 작업이 있고 비밀값이 섞일 수 있습니다.

### 4.7 실시간 다국어(`L10n`) 및 포맷 무결성 검증
- `en.lproj` 기본 폴백과 `ko.lproj` 번들을 내장하고 `@Observable LocalizationObserver`를 통해 재시작 없이 즉시 언어를 전환합니다.
- `LocalizationTests`가 매 테스트 실행 시 영/한 전체 문자열 키 집합과 위치 지정 포맷(`%1$@`, `%2$d`)의 100% 일치를 자동 검증합니다.
