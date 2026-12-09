# zdmcpterm for Windows — 설치와 MCP 설정

> 테스트용 미리보기 빌드입니다. 서명되지 않은 MSI입니다.
>
> 이 문서는 설치 폴더(`C:\Program Files\zdmcpterm\MCP_SETUP.ko.md`)에 함께 설치됩니다. 시작 메뉴의 **zdmcpterm MCP Setup Guide**로도 열 수 있습니다.

## 1. 설치 파일 고르기

| 파일 | 대상 PC |
|---|---|
| `zdmcpterm-<버전>-win-x64.msi` | 일반 Intel/AMD Windows 10·11 (대부분 이것) |
| `zdmcpterm-<버전>-win-arm64.msi` | ARM Windows (Snapdragon 노트북, Mac의 Windows VM 등) |

- 내 PC가 어느 쪽인지는 **설정 → 시스템 → 정보 → 시스템 종류**에서 확인합니다(`x64 기반 프로세서` 또는 `ARM 기반 프로세서`).
- .NET 런타임이 함께 들어 있어서 따로 설치할 것은 없습니다.

## 2. 설치와 실행

1. MSI를 더블클릭해 설치합니다.
   - 서명되지 않은 파일이라 **"Windows의 PC 보호"** 창이 뜨면 **추가 정보 → 실행**을 누르세요.
   - 관리자 권한(UAC) 확인 창이 뜹니다.
2. 설치 위치는 `C:\Program Files\zdmcpterm\`입니다. 시작 메뉴에 **zdmcpterm**과 **zdmcpterm MCP Setup Guide**가 생깁니다.
3. 처음 실행하면 Local 그룹에 PowerShell 터미널 하나가 열립니다.
4. 사용자 데이터는 `%LOCALAPPDATA%\zdmcpterm\`에 저장됩니다.
   - `workspace.json`: 터미널 목록과 설정
   - `mcp-auth.json`: MCP 토큰
5. 제거와 업데이트
   - 제거는 **설정 → 앱 → 설치된 앱 → zdmcpterm → 제거**에서 합니다.
   - 제거해도 사용자 데이터 폴더는 남습니다. 완전히 지우려면 그 폴더도 지우세요.
   - 새 버전 MSI를 설치하면 이전 버전을 자동으로 대체합니다.

## 3. AI 클라이언트에 MCP 연결

앱이 실행 중이면 MCP 서버가 `http://127.0.0.1:24580/mcp`에서 기다립니다. 이 주소는 이 PC 안에서만 접속할 수 있습니다.

툴바 오른쪽의 **`MCP :24580`** 버튼이나 `Ctrl+Alt+Shift+,`로 **MCP 설정** 창을 엽니다. 이 창에서 토큰을 복사할 수 있고, 아래 두 방식의 설정 JSON도 실제 토큰과 경로가 채워진 채로 복사할 수 있습니다.

### 3-1. Streamable HTTP 방식 (Claude Code, Cursor, Windsurf 등)

```json
{
  "mcpServers": {
    "zdmcpterm": {
      "url": "http://127.0.0.1:24580/mcp",
      "headers": {
        "Authorization": "Bearer <MCP 설정 창에서 복사한 토큰>"
      }
    }
  }
}
```

Claude Code에서는 명령 한 줄로 추가할 수 있습니다.

```powershell
claude mcp add --transport http zdmcpterm http://127.0.0.1:24580/mcp --header "Authorization: Bearer <토큰>"
```

### 3-2. stdio 브리지 방식 (Claude Desktop처럼 stdio만 지원하는 클라이언트)

설치 폴더의 `zdmcpterm-mcp.exe`가 브리지입니다. 토큰은 `%LOCALAPPDATA%\zdmcpterm\mcp-auth.json`에서 자동으로 읽으므로 설정에 넣지 않아도 됩니다.

```json
{
  "mcpServers": {
    "zdmcpterm": {
      "command": "C:\\Program Files\\zdmcpterm\\zdmcpterm-mcp.exe"
    }
  }
}
```

- Claude Desktop의 설정 파일은 `%APPDATA%\Claude\claude_desktop_config.json`입니다. 고친 뒤 Claude Desktop을 다시 시작하세요.
- 브리지는 zdmcpterm 앱이 켜져 있어야 동작합니다. 앱이 꺼져 있으면 오류 -32000이 납니다.

### 3-3. 연결 확인

1. 클라이언트에 "zdmcpterm 터미널 목록 보여줘"처럼 요청합니다. `list_terminals`가 호출되면 연결된 것입니다.
2. 명령을 실행하는 요청(`run_command`, `send_input`)을 보내면 앱에 **승인 카드**가 뜹니다. 허용하거나 거절하세요.
3. 호출 기록은 **활동 로그**(`Ctrl+Alt+Shift+M`)에서 볼 수 있습니다.

제공 도구(21개): `list_groups`, `list_terminals`, `create_terminal`, `open_terminal`, `reconnect_terminal`, `close_terminal`, `rename_terminal`, `list_terminal_snapshots`, `export_terminals`, `import_terminals`, `reset_terminals`, `read_focused_terminal`, `read_terminal_screen`, `read_terminal_output`, `send_input`, `run_command`, `broadcast_to_group`, `list_special_keys`, `send_special_key`, `request_terminal_approval`, `request_special_key_approval`.

## 4. SSH 공개키 등록 (zd-copy-id)

Windows에는 `ssh-copy-id`가 없어서 같은 일을 하는 `zd-copy-id`를 함께 설치합니다. 설치 폴더의 `bin`이 PATH에 추가되므로, 설치 뒤 새로 연 명령 창(cmd, PowerShell, zdmcpterm 터미널)에서 바로 쓸 수 있습니다.

```powershell
zd-copy-id user@server            # ~/.ssh/id_ed25519.pub (없으면 id_ecdsa, id_rsa)를 등록
zd-copy-id -i C:\keys\work user@server -p 2222
```

- 비밀번호를 한 번 입력하면 서버의 authorized_keys에 키를 추가하고, 그 키만으로 로그인되는지 확인합니다.
- 서버가 Linux·macOS이면 `~/.ssh/authorized_keys`에 넣습니다.
- 서버가 Windows(OpenSSH 서버)이면 계정에 따라 넣는 곳이 다릅니다.
  - 일반 계정: `%USERPROFILE%\.ssh\authorized_keys`
  - Administrators 그룹 계정: `C:\ProgramData\ssh\administrators_authorized_keys`. 이 파일의 권한도 Windows OpenSSH가 요구하는 대로(Administrators, SYSTEM만) 맞춥니다.
- 이미 등록된 키면 다시 넣지 않습니다. 그래도 넣으려면 `-f`, 어떤 키를 쓸지 확인만 하려면 `-n`을 붙입니다.
- 키가 없으면 먼저 `ssh-keygen -t ed25519`로 만드세요.
- 접속에는 Windows에 들어 있는 `ssh.exe`를 씁니다. `-o`, `-J` 옵션과 `~/.ssh/config`도 그대로 적용됩니다.

## 5. 주요 단축키

macOS의 ⌘는 Windows에서 Ctrl+Shift이고, ⌘⌥나 ⌘⇧는 Ctrl+Alt+Shift입니다.

| 동작 | 키 |
|---|---|
| 새 로컬 탭 / 새 터미널 | `Ctrl+Shift+T` / `Ctrl+Shift+N` |
| 오른쪽 분할 / 아래 분할 | `Ctrl+Shift+D` / `Ctrl+Alt+Shift+D` |
| 패인 닫기 / 재연결 / 화면 지우기 | `Ctrl+Shift+W` / `Ctrl+Shift+R` / `Ctrl+Shift+K` |
| 다음 탭 / 이전 탭 | `Ctrl+Tab` / `Ctrl+Shift+Tab` |
| 사이드바 / 브로드캐스트 바 | `Ctrl+Alt+Shift+S` / `Ctrl+Alt+Shift+B` |
| MCP 설정 / 활동 로그 | `Ctrl+Alt+Shift+,` / `Ctrl+Alt+Shift+M` |
| 특수키 창 / 특수키 1~3 | `Ctrl+Alt+Shift+K` / `Ctrl+Alt+Shift+1~3` |
| 모양(테마·글꼴·언어) | `Ctrl+Alt+Shift+T` |
| 글꼴 크게 / 작게 / 기본 크기(13) | `Ctrl+Shift+=` / `Ctrl+Shift+-` / `Ctrl+Alt+Shift+0` |

## 6. 이 빌드의 제한

- 백업 메뉴와 내보내기·가져오기 메뉴는 아직 없습니다. 같은 기능의 MCP 도구 `export_terminals`, `import_terminals`는 동작합니다.
- 터미널 안에서 찾기(macOS의 ⌘F)는 아직 없습니다.
- 언어를 바꾸면 모양 창, 메뉴, 알림에는 바로 반영됩니다. 메인 창의 툴바, 사이드바, 탭 바는 앱을 다시 실행해야 바뀝니다.
- 테마의 선택 영역 색과 배경 투명도는 아직 적용되지 않습니다.
- 문제를 알려 주실 때
  - 재현 순서와 Windows 버전을 함께 알려 주세요.
  - `mcp-auth.json`에는 토큰이 들어 있으니 보내지 마세요.
