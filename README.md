# 콜리본 (Collivon)

팀 대화와 AI 코딩 작업을 한 화면에서 함께 보는 Windows 앱입니다. 채팅에서 `@Codex`나 `@Claude`에게 일을 맡기면 팀원 모두가 진행 과정을 보고, 질문에 답하고, 바뀐 파일을 검토한 뒤 반영합니다.

[useatrium/atrium](https://github.com/useatrium/atrium)을 .NET 10과 WPF로 옮기고 수정한 프로젝트입니다. 원본 프로젝트와 제휴하거나 보증받은 관계가 아닙니다.

![AI가 바꾼 파일을 팀이 검토하는 화면](docs/images/review.png)

**[최신 버전 내려받기](https://github.com/kei-soft/Collivon-v2/releases/latest)** · [사용 안내](GUIDE.md) · [팀 서버 운영](TEAM.md)

## 할 수 있는 일

- **팀 대화:** 공개 채널, 비공개 방, DM, 답글, 멘션, 파일 첨부, 통합 검색을 씁니다.
- **함께 보는 AI 작업:** 준비, 작업, 검증, 팀 검토 단계가 모두에게 보입니다. 실행 제어권은 한 명이 갖고, 다른 팀원은 지시를 제안하거나 제어권을 요청합니다.
- **검토 후 반영:** AI가 바꾼 내용은 바로 적용되지 않고 작업 보드에 쌓입니다. 비교해 본 뒤 반영합니다.
- **공동 문서:** 방마다 문서를 함께 편집하고 이력을 봅니다.
- **휴대폰:** 앱 설치 없이 브라우저로 대화하고, AI 작업을 시작하거나 멈추고, 질문에 답합니다.
- **개인 작업 화면:** PC에 설치한 Codex와 Claude Code CLI를 프로젝트별로 실행하고 Git 변경을 확인합니다.

| AI의 질문에 답하기 | 대화를 크게 보기 |
| --- | --- |
| ![AI 질문 화면](docs/images/question.png) | ![대화 화면](docs/images/chat.png) |

휴대폰에서도 같은 방과 작업을 봅니다.

<img src="docs/images/phone-chat.png" width="260" alt="휴대폰 대화 화면"> <img src="docs/images/phone-ai.png" width="260" alt="휴대폰 AI 작업 화면">

테마는 작업, 문서, 메신저, 다크 네 가지입니다.

![테마 네 가지](docs/images/themes.png)

화면 속 이름과 작업 내용은 예시입니다.

## 설치

필요한 것은 Windows 10 빌드 19041 이상(x64)과 [Docker Desktop](https://www.docker.com/products/docker-desktop/)입니다. .NET은 따로 설치하지 않아도 됩니다.

1. [릴리스](https://github.com/kei-soft/Collivon-v2/releases/latest)에서 `Collivon-2.0.0-win-x64.zip`을 받아 원하는 폴더에 풉니다.
2. Docker Desktop을 켭니다. 푼 폴더에서 PowerShell을 열고 데이터베이스를 한 번만 준비합니다.

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Setup-Postgres.ps1
   ```

3. `Collivon.exe`를 실행하고 아이디와 비밀번호를 정해 가입합니다. 첫 사용자가 관리자입니다.

실행 파일에 코드 서명이 없어 Windows가 처음에 경고를 띄울 수 있습니다. 받은 파일이 맞는지는 릴리스의 `SHA256SUMS.txt`와 `Get-FileHash` 결과를 비교해 확인하세요.

### 기능별로 더 필요한 것

| 쓰려는 기능 | 추가로 필요한 것 |
| --- | --- |
| 대화, 공동 문서, 작업 보드 | 없음 |
| 파일 첨부 | `Setup-MinIO.ps1`을 한 번 실행 |
| 개인 작업 화면 (`Collivon.exe --personal`) | Codex 또는 Claude Code CLI 설치와 로그인. Docker는 필요 없음 |
| 팀 방의 AI (`@Codex`, `@Claude`) | WSL Ubuntu의 K3s에 설치한 Centaur와 모델 인증. [설정 방법](TEAM.md#centaur) |
| 여러 PC, 휴대폰 접속 | 독립 팀 서버. [설정 방법](TEAM.md#독립-서버와-계정), [휴대폰](TEAM.md#휴대폰에서-이어서-하기) |

독립 팀 서버는 릴리스의 `Collivon-Team-Server-2.0.0.zip`에 있습니다. 실행하려면 ASP.NET Core 10 Runtime과 PostgreSQL이 필요합니다.

## 알아 둘 점

- AI에게 일을 맡기면 확인창에 표시된 파일과 대화가 선택한 AI 제공자에게 전송됩니다. 이용 요금은 각 제공자의 계정에 청구됩니다.
- 대화와 문서는 서버 데이터베이스와 백업에 암호화하지 않은 상태로 저장됩니다.
- 팀 서버를 인터넷에 직접 공개하지 말고 VPN 안에서 쓰는 것을 권장합니다.

## 소스에서 빌드하기

Windows, .NET 10 이상의 SDK, Git이 필요합니다.

```powershell
dotnet build Collivon.slnx -c Release
./Installer/PublishPractice.ps1
```

두 번째 명령은 `publish/Collivon.exe`를 만듭니다. 테스트 실행과 MSI 만들기는 [사용 안내](GUIDE.md#소스-빌드-및-검증)에 있습니다.

## 라이선스

[GNU Affero General Public License v3.0 이상](LICENSE)으로 배포합니다. 원본 Atrium의 저작권과 수정 내역은 [NOTICE](NOTICE), 사용한 패키지와 글꼴의 라이선스는 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)에 있습니다. 수정한 버전을 배포하거나 네트워크로 제공하면 사용자가 그 버전의 소스 코드를 받을 수 있게 해야 합니다.
