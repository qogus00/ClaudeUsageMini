# ClaudeUsageMini

claude.ai 계정의 사용량(세션 · 주간 · 채팅 · Cowork)을 작은 창으로 항상 표시하는 Windows 프로그램입니다.

- 가장 오른쪽 모니터의 오른쪽 아래에 고정 표시 (위치 잠금 해제 후 드래그 이동 가능)
- 주간 항목에 월~금 5일 기준 **오늘까지의 권장 사용량** 세로선과 % 표시, 초과분은 연한 빨강
- 5분마다 자동 갱신, 더블클릭 시 사용량 페이지 열기, 우클릭 메뉴로 설정
- .NET Framework 4.x (Windows 기본 내장) 사용 — 별도 설치 없음, exe 하나로 실행
- 새 버전이 올라오면 알림 → **확인**을 누르면 자동 업데이트 후 재실행

## 사용법
1. `ClaudeUsageMini.exe` 를 내려받아 원하는 폴더에 두고 실행합니다.
2. 처음 실행 시 세션키를 입력합니다.
   크롬에서 claude.ai 로그인 → F12 → Application → Cookies → https://claude.ai → `sessionKey` 의 Value 복사 → 붙여넣기
   (세션키는 이 PC의 Windows 사용자 계정으로 암호화되어 `%APPDATA%\ClaudeUsageMini\config.ini` 에 저장됩니다. 다른 사람에게 보여주지 마세요.)
3. 우클릭 메뉴에서 Windows 시작 시 실행, 갱신 주기, 위치 잠금 등을 설정합니다.

## 업데이트 배포 방법 (관리자용)
1. 소스 수정 후 `ClaudeUsageMini.cs` 의 `AssemblyVersion` 을 올리고 `build.bat` 으로 빌드합니다.
2. 이 저장소에 새 `ClaudeUsageMini.exe` 와 `version.txt` 를 올립니다.
   `version.txt` 1행 = 새 버전 번호(예: 1.0.1), 2행부터 = 변경 내용(알림 창에 표시됨)
3. 실행 중인 프로그램은 시작 후 약 8초, 이후 6시간마다 확인해 알림을 띄웁니다. (우클릭 → 업데이트 확인으로 즉시 확인 가능)

※ claude.ai 웹이 내부적으로 쓰는 사용량 주소를 사용하므로, 사이트가 바뀌면 동작하지 않을 수 있습니다.
