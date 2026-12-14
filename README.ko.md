<div align="center">

  <img src="docs/assets/icon.png" alt="zdmcpterm 아이콘" width="108" height="108">

  # zdmcpterm

  **다중 OpenSSH 서버 운영과 Human-in-the-Loop MCP 자동화를 위해 설계된 macOS·Windows용 네이티브 Ghostty 기반 터미널**

  <p>
    <img src="https://img.shields.io/badge/Platform-macOS%2014%2B%20%7C%20Windows%2011-000000?style=flat-square" alt="macOS 14+ 및 Windows 11">
    <img src="https://img.shields.io/badge/Swift-6.2-F05138?style=flat-square&logo=swift&logoColor=white" alt="Swift 6.2">
    <img src="https://img.shields.io/badge/Engine-libghostty-10B981?style=flat-square" alt="libghostty">
    <img src="https://img.shields.io/badge/MCP-2025--03--26-3B82F6?style=flat-square" alt="MCP 2025-03-26">
    <img src="https://img.shields.io/badge/i18n-EN%20%7C%20KO-8B5CF6?style=flat-square" alt="English and Korean">
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-22C55E?style=flat-square" alt="MIT License"></a>
  </p>

  <p>
    <a href="README.md">English</a> ·
    <strong>한국어</strong> ·
    <a href="docs/ARCHITECTURE_AND_DECISIONS.ko.md">아키텍처 문서</a> ·
    <a href="SECURITY.md">보안 정책</a> ·
    <a href="CONTRIBUTING.md">기여 안내</a>
  </p>

</div>

https://github.com/user-attachments/assets/4148493d-8aa5-4fad-a7f0-cfde61388139

---

## 왜 zdmcpterm인가요?

기존 터미널과 AI 에이전트용 MCP 도구 사이에는 구조적인 단절이 있습니다.

- **기존 고성능 터미널** (`Ghostty`, `iTerm2`, `WezTerm`)은 사람에게는 빠르고 쾌적하지만, AI 에이전트가 실시간 원격 세션을 직접 읽거나 제어할 수 없어 매번 출력을 복사·붙여넣어야 합니다.
- **헤드리스(Headless) SSH MCP 서버**는 눈에 보이지 않는 백그라운드에서 명령을 실행하므로 에이전트가 무엇을 하는지 실시간 확인이 불가능하고, 대화형 프롬프트(`sudo`, 호스트 키 확인, 2FA/OTP)에서 멈추거나 서버 재부팅 시 세션을 잃어버리며, 비밀번호를 평문 `.env`나 LLM 컨텍스트에 노출해야 합니다.

**`zdmcpterm`은 사람과 AI 에이전트가 완전히 동일한 터미널 화면을 공유합니다.** 모든 MCP 도구 호출은 눈앞에 보이는 네이티브 `libghostty` 터미널 탭·분할 패인 위에서 동작하며, **광역·그룹별·터미널별 3계층 승인 정책**과 **인메모리 전용 특수키(1~3)** 로 안전하게 통제됩니다.

| 비교 항목 | 기존 터미널 (`iTerm2`, `Ghostty`) | 헤드리스 SSH MCP 서버 | **zdmcpterm** |
| :--- | :---: | :---: | :---: |
| `libghostty` 터미널 엔진(macOS는 Metal GPU) & 480+ 테마 | ✅ | ❌ | **✅** |
| 사람과 AI 에이전트의 실시간 화면 공유 | ❌ | ❌ (블랙박스) | **✅** |
| 다중 터미널 & `1:N` 분할 패인 정밀 라우팅 | ❌ | ⚠️ 제한적 | **✅ (`session_id` / `#short_id`)** |
| 다계층 승인 정책 (`광역` × `그룹` × `터미널`) | 해당 없음 | ⚠️ 정적 규칙 | **✅ 실시간 앱 내 승인 + 읽기 전용 잠금** |
| 비밀번호·토큰 비노출 자동 입력 (`sudo`, 배포 해시) | 수동 타이핑 | ❌ 평문 / `.env` 노출 | **✅ 인메모리 전용 특수키 3개** |
| 재부팅 대응 제자리 재접속 (`reconnect_terminal`) | 수동 재접속 | ❌ 세션 단절 | **✅ 자동 폴링 + 동일 `session_id` 유지** |
| 순정 OpenSSH 호환 (`~/.ssh/config`, `ProxyJump`, 키체인) | ✅ | ⚠️ 별도 SSH 라이브러리 | **✅ 네이티브 PTY 안에서 시스템 `ssh` 직접 구동** |

---

## 핵심 기능

### 1. MCP로 연동되는 다중 터미널 & `1:N` 분할 패인 제어
- **내장 MCP `2025-03-26` 서버**: 루프백 전용(`127.0.0.1:24580/mcp`) Streamable HTTP 서버와 Bearer 토큰 인증을 내장하며, Claude Desktop 등 stdio 전용 클라이언트를 위한 경량 브릿지(`zdmcpterm-mcp`)를 앱 번들 안에 함께 포함합니다.
- **정밀 세션 식별**: 모든 터미널 프로필은 대소문자 무시 전역 고유 이름(`prod-api-1`, `k8s-node-02`)을 가지며, 동일 호스트를 여러 탭이나 분할 패인(`⌘D` / `⌘⇧D`)으로 열어도 고유 `session_id`(UUID 및 `#short_id`)로 엄격히 격리되어 패인 간 명령 혼선을 원천 차단합니다. 탭을 우클릭해 같은 터미널을 새 탭이나 우측·하단 분할로 하나 더 열거나, 이름을 바꾸거나 `session_id`를 복사할 수 있으며, 바꾼 이름은 MCP에서 세션 `title`로 조회됩니다.
- **이중 화면 읽기**:
  - `read_terminal_screen`: Ghostty가 렌더링한 2D 화면 텍스트를 읽어 `htop`, `vim`, `nmtui`, `kubectl` 같은 TUI 화면을 정확히 파악합니다.
  - `read_terminal_output`: 단조 증가 시퀀스(`since_seq`) 기반 링 버퍼로 대량 빌드·설치 로그를 누락 없이 스트리밍 조회합니다.
- **그룹 브로드캐스트**: `broadcast_to_group` 도구 또는 브로드캐스트 바(`⌘⇧B`, 실시간 키 입력 동기화 포함)로 그룹 내 모든 활성 서버에 동시에 명령을 전송하며, `읽기 전용` 터미널은 자동으로 보호합니다.

### 2. 자유로운 그룹핑 & 완벽한 OpenSSH 호환
- **그룹별 독립 워크스페이스**: 아이콘·강조색을 지정해 로컬/원격 서버를 원하는 그룹 단위로 묶고 드래그 앤 드롭(`⌘⌥↑` / `⌘⌥↓`)으로 정렬할 수 있습니다. 좌측에서 그룹을 전환하면 백그라운드 SSH 연결을 끊지 않은 채 해당 그룹의 탭·분할 레이아웃으로 즉시 전환됩니다.
- **`~/.ssh/config` 원클릭 가져오기**: `Include` 지시자까지 재귀 파싱하여 기존 호스트 설정을 손쉽게 등록합니다.
- **100% 네이티브 OpenSSH**: 의사 터미널 안에서 시스템 `ssh`를 실행하므로(macOS는 `forkpty`로 `/usr/bin/ssh`, Windows는 ConPTY로 OpenSSH 클라이언트) `ProxyJump`, `ssh-agent`, macOS 키체인, `ControlMaster`, 하드웨어 보안키(YubiKey/FIDO2), MFA 프롬프트가 그대로 동작합니다.

### 3. 특수키 3개로 대량 서버 설치·배포 자동화 (인메모리 전용)
수십 대의 리눅스 서버에 패키지를 설치하거나 `sudo` 작업을 자동화할 때 매번 비밀번호 입력에서 멈추거나, AI에게 평문 비밀번호를 알려줘야 하는 문제를 해결합니다.

- **툴바 중앙 특수키 슬롯 `1`~`3` (`⌘⌥1`~`3`)**: `sudo`/root 비밀번호, 배포 토큰, 패스프레이즈 등 최대 3개의 비밀값을 자동 `Enter` 옵션과 함께 등록합니다.
- **완전한 인메모리 격리 (Zero-Knowledge)**:
  - 디스크(`workspace.json`)에 절대 저장되지 않으며 앱 종료 즉시 메모리에서 소거됩니다.
  - `list_special_keys` 응답, 오류 메시지, 활동 로그 어디에도 원문이 노출되지 않으며, AI 에이전트는 원문을 전혀 모른 채 `send_special_key(slot: 1)`로 터미널에 안전하게 주입합니다.
- **일반 MCP 승인과 완전히 분리된 전용 승인 게이트**: 터미널이 `항상 허용` 상태이더라도 특수키는 별도의 `SpecialKeyApprovalManager`를 거칩니다 (**1회 허용**, **시간제 `5분`~`8시간`**, **앱 종료 시까지 허용**). 키 값을 변경하면 기존 허가가 즉시 자동 취소됩니다.

### 4. 광역 · 그룹별 · 터미널별 3계층 승인 정책 & 사전 승인
개발용 로컬 셸부터 운영 DB 서버까지 환경 중요도에 맞춰 세밀한 권한 제어가 가능합니다.

- **광역(전역) 보안 모드**:
  - **엄격 (Strict)**: 모든 쓰기/실행 도구 호출마다 사용자 확인을 요청합니다.
  - **스마트 (Smart · 기본값)**: 화면 읽기와 안전한 로컬 명령은 즉시 허용하고, 원격 SSH 명령·그룹 브로드캐스트·12종 이상의 위험 명령 패턴(`rm -rf`, `sudo`, `mkfs`, `dd`, `shutdown`/`reboot`, `git push --force` 등)·사용자 지정 정규식에만 승인을 요청합니다.
  - **자동 허용 (Auto-Approve)**: 차단 패턴을 제외한 명령을 자동 허용합니다.
- **그룹 기본값 & 터미널별 개별 권한**: 그룹 단위 또는 개별 터미널마다 `기본값(전역 정책)`, `항상 허용`, `항상 확인`, **`읽기 전용(Read-Only)`** 을 덮어쓸 수 있습니다. `읽기 전용`으로 잠근 운영 터미널은 AI가 화면 로그만 읽을 수 있고 어떠한 키 입력도 전송할 수 없습니다.
- **장시간 자동화를 위한 사전 승인 (`request_terminal_approval`, `request_special_key_approval`)**: 대량 설치나 리부팅 자동화를 시작하기 전 에이전트가 작업 사유와 희망 시간(`10분`~`8시간`)을 담아 사전 허가를 요청할 수 있어, 처음 한 번만 승인하고 자리를 비울 수 있습니다.
- **직관적인 상태 표시 & 감사 로그**: 접속 상태 원형 LED(연결 중 점멸 / 연결 완료 고정)와 구분되는 **사각 MCP 권한 배지**(200ms 즉시 툴팁) 및 실시간 **MCP 활동 로그(`⌘⇧M`)** 드로어를 제공합니다.

### 5. 편리한 재접속 연동 (`reconnect_terminal` & 자동 재연결)
커널 업데이트, 드라이버 설치, 서버 재부팅 중 연결이 끊겨도 자동화 흐름이 끊기지 않습니다.

- **제자리 재접속 (`reconnect_terminal`)**: 기존 탭·분할 패인 위치와 **`session_id`를 그대로 유지한 채** 재연결하므로 에이전트가 다음 단계 작업을 곧바로 이어갈 수 있습니다.
- **자동 재시도 폴링**: `initial_delay_seconds`, `retry_interval_seconds`, `timeout_seconds` 옵션으로 서버가 부팅을 마치고 SSH가 열릴 때까지 자동으로 재시도하며, UI에서도 원클릭 **자동 재연결** 배너(`⌘R`)를 제공합니다.
- **지능형 프롬프트·오류 감지**: `SSHConnectionStateDetector`가 접속 배너와 실제 셸 진입을 구분하고, 대화형 입력 대기(`password`, `passphrase`, `host_key_verification`, `otp`)나 재시도 불가능한 치명적 오류(`host_key_changed`, `permission_denied`, `could_not_resolve_hostname`)를 즉시 감지해 무한 대기를 방지합니다.

### 6. 네이티브 macOS·Windows 앱 & 실시간 영/한 전환
- **Windows 11 앱**: 같은 그룹, 분할 패인, 승인 정책, MCP 서버를 갖춘 WPF 앱입니다. 터미널 엔진은 `libghostty-vt`, 로컬 셸은 ConPTY를 쓰고, 한글 IME 입력을 지원하며, Windows용 `ssh-copy-id`인 `zd-copy-id`를 함께 설치합니다.
- **Ghostty (`libghostty`) Metal GPU**: 480개 이상의 내장 테마 실시간 미리보기, CoreText 글꼴 크기 조절(`⌘+` / `⌘-` / `⌘0`), 화면·스크롤백 찾기와 결과 강조(`⌘F`), 한글 두벌식 IME 상태와 무관한 단축키(`⌘C` / `⌘V` / `⌘A`) 완벽 호환.
- **AI CLI 이미지 붙여넣기**: 로컬 터미널에서 클립보드에 스크린샷 같은 이미지가 있을 때 `⌘V`를 누르면, 이미지를 본인만 읽을 수 있는 임시 파일로 저장하고 그 경로를 붙여넣습니다. 임시 파일은 앱을 종료할 때 지웁니다. Claude Code는 이 경로를 `[Image #N]`으로 첨부합니다.
- **클릭할 수 있는 파일 경로 (Mac)**: 로컬 터미널에 나온 전체 경로와 상대 경로에 마우스를 올리면, 실제로 있는 파일·폴더일 때 밑줄이 그어집니다. 클릭하면 Finder에서 보거나 경로를 복사할 수 있습니다.
- **원격 세션에 로컬 파일 드롭**: Finder에서 파일을 SSH 터미널로 드래그하면 **원격 서버에 업로드**와 **로컬 경로 붙여넣기** 중에서 고를 수 있습니다. 업로드는 `scp`로 원격 셸의 현재 폴더(셸이 OSC 7로 알려줄 때) 또는 `~/zdmcpterm-uploads`에 복사하고, 같은 이름이 있으면 덮어쓰지 않고 새 이름을 붙이며, 원격 경로를 프롬프트에 입력하거나 클립보드에 복사합니다. 원격 Claude Code가 로컬 파일을 바로 참조할 수 있습니다. 세션마다 OpenSSH `ControlMaster` 소켓으로 터미널의 로그인을 재사용하므로 비밀번호·OTP 서버도 다시 로그인하지 않습니다. 끄려면 프로필의 추가 인자에 `-o ControlMaster=no`를 넣으세요. 로컬 터미널은 지금처럼 경로를 붙여넣습니다. Windows에서도 Explorer의 파일을 같은 방법으로 놓을 수 있습니다. 로컬 터미널에는 그 셸에 맞게 인용한 경로가 들어가고, 업로드는 Windows의 OpenSSH에 `ControlMaster`가 없어 키나 ssh-agent로 따로 로그인합니다(비밀번호만 받는 서버는 `zd-copy-id`로 키를 등록하세요).
- **실시간 다국어(i18n)**: 영어(`en`) 기본 + 한국어(`ko`) 지원. **모양 및 언어(`⌘⌥T`)** 에서 세션을 끊지 않고 즉시 UI 언어를 전환할 수 있습니다.

---

## 빠른 시작 (Quickstart)

### 요구 사항
- **macOS 14.0 (Sonoma)** 이상, 또는 **Windows 11** (x64·ARM64, ARM64에서 검증)
- **Swift 6.2+ / Xcode 16.3+** (소스에서 빌드 시)

### DMG로 간편 설치 (권장)

[GitHub Releases](https://github.com/sayzard/zdmcpterm/releases)에서 Apple 공증이 완료된 최신 Universal(`arm64` + `x86_64`) `.dmg` 파일을 내려받아 열고 **`zdmcpterm.app`** 을 **`Applications`** 폴더로 드래그하세요.

### 소스 빌드 및 실행

```bash
git clone https://github.com/sayzard/zdmcpterm.git
cd zdmcpterm

# 전체 단위·보안·다국어·MCP 통합 테스트 실행
swift build --product zdmcpterm-mcp && swift test

# 릴리즈 zdmcpterm.app 번들 생성
./scripts/build-app.sh

# 선택: Universal (arm64 + x86_64) 서명·공증 macOS .dmg 인스톨러 패키징
NOTARY_PROFILE=<keychain-profile> ./scripts/build-dmg.sh

# 응용 프로그램 폴더로 복사 및 실행
cp -R build/zdmcpterm.app /Applications/
open /Applications/zdmcpterm.app
```

---

## AI 클라이언트 MCP 연동

상단 툴바의 **`MCP :24580`** 버튼을 누르면 자동 생성된 Bearer 토큰이 포함된 설정 JSON을 원클릭으로 복사할 수 있습니다.

### Streamable HTTP (Cursor, Windsurf, Claude Code, Antigravity)

```json
{
  "mcpServers": {
    "zdmcpterm": {
      "url": "http://127.0.0.1:24580/mcp",
      "headers": {
        "Authorization": "Bearer <앱 내 MCP 설정에서 복사>"
      }
    }
  }
}
```

### Stdio 브릿지 (Claude Desktop 등)

```json
{
  "mcpServers": {
    "zdmcpterm": {
      "command": "/Applications/zdmcpterm.app/Contents/Helpers/zdmcpterm-mcp"
    }
  }
}
```

### 음성 · AI 도구에 포커스 맥락 제공

PedalVoice 같은 음성 · AI 도구는 지금 보고 있는 터미널을 zdmcpterm에 물어볼 수 있습니다. zdmcpterm이 맨 앞 앱이면
도구가 앱의 `Info.plist`에 선언된 `zdmcpterm-mcp focus-context`를 실행합니다. 이 명령은 포커스된 패인의 제목, 그룹,
작업 디렉터리, Git 브랜치, 최근 출력을 돌려주므로 화면을 지운 뒤에도 도구가 맥락으로 쓸 수 있습니다. 플러그인은
필요 없고 MCP 서버만 켜져 있으면 됩니다. 자세한 내용은 [docs/FOCUS_CONTEXT.md](docs/FOCUS_CONTEXT.md)를 참고하세요.

---

## 제공 MCP 도구 요약 (21 Tools · 3 Resources)

- **그룹 · 세션 관리**: `list_groups`, `list_terminals`, `create_terminal`, `open_terminal`, `reconnect_terminal`, `close_terminal`, `rename_terminal`
- **목록 내보내기 · 가져오기 · 초기화**: `list_terminal_snapshots`, `export_terminals`, `import_terminals`, `reset_terminals`
- **화면 · 출력 읽기**: `read_focused_terminal`, `read_terminal_screen`, `read_terminal_output`
- **명령 실행 · 브로드캐스트**: `send_input`, `run_command`, `broadcast_to_group`
- **인메모리 특수키 (1~3)**: `list_special_keys`, `send_special_key`
- **사전 승인**: `request_terminal_approval`, `request_special_key_approval`
- **리소스**: `zdmcpterm://groups`, `zdmcpterm://terminals/{unique_name}/screen`, `zdmcpterm://terminals/{unique_name}/log`

`run_command`는 명령이 끝날 때까지(또는 `timeout_seconds`, 기본 5초·최대 60초) 기다린 뒤 출력과 함께 다음을 돌려줍니다.

- `completed`: 끝났으면 `true`, 아직 실행 중이면 `false`, 알 수 없으면 `null`입니다. 원격 셸이 OSC 133 표식을 보내지 않는 SSH 세션은 출력이 잠시 멈추면 `null`로 돌아옵니다. 이런 세션에서 오래 걸리는 명령에는 `wait_for`(정규식)를 함께 주세요. 출력이 일치하는 순간 돌아옵니다.
- `command_exit_code`: 명령 자체의 종료 코드입니다. `exit_code`는 세션이 끊긴 뒤의 종료 코드입니다.
- `truncated`: 출력이 너무 길어 앞부분이 사라졌으면 `true`입니다.

다른 프로그램이 실행 중인 터미널이면 아무것도 입력하지 않고 `TERMINAL_BUSY` 오류를 냅니다(`allow_busy: true`면 그대로 입력). 화면 끝부분(`screen_tail`)에는 이전 작업의 비밀값이 보일 수 있어 `include_screen_tail: true`일 때만 돌려줍니다.

상세 아키텍처와 설계 근거는 [docs/ARCHITECTURE_AND_DECISIONS.ko.md](docs/ARCHITECTURE_AND_DECISIONS.ko.md) (영문 원본: [docs/ARCHITECTURE_AND_DECISIONS.md](docs/ARCHITECTURE_AND_DECISIONS.md))에서 확인하실 수 있습니다.

---

## 라이선스 및 오픈소스 고지

- **라이선스**: [MIT License](LICENSE)
- **오픈소스 감사**: [Ghostty](https://github.com/ghostty-org/ghostty), [`Lakr233/libghostty-spm`](https://github.com/Lakr233/libghostty-spm), [`Lakr233/DisplayLink`](https://github.com/Lakr233/DisplayLink) (MIT) 기반으로 제작되었습니다.
