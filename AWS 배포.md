# AWS 배포 — 내 서버로 운영하기

강사 서버 대신 내 AWS 계정의 EC2 한 대로 HelloServer를 운영한다. 흐름은 강사 서버와 같다.
**코드는 GitHub에 올리고, 서버는 `deploy` 한 줄로 GitHub 최신 코드를 받아 스스로 빌드·재시작한다.**

> (가정) 표시는 아직 정하지 않은 값이다. 정하면 이 문서와 `appsettings.json`을 같이 고친다.

## 전체 그림

```
내 PC                                   EC2 (Ubuntu)
 ├─ 코드 고치고 git push ─────────▶ GitHub
 │                                     │
 ├─ ssh (등록된 열쇠만) ──────────▶ ~/server/deploy/deploy.sh
 │                                     └─ git pull → dotnet publish → systemctl restart → /status 확인
 │
 └─ 유니티 ── ws://<고정 주소>:5000/room?code=ABCD ──▶ HelloServer (systemd: helloserver)

EventBridge Scheduler ── 매일 08:00 시작 / 00:00 정지
AWS Budgets ── 80%·100% 메일, 100%에서 인스턴스 정지
```

세 가지 상한: **비용**(Budgets), **운영 시간**(EventBridge), **동시 접속**(서버 설정 `Server:MaxConnections`).

## 1. 접속 열쇠 — 등록한 터미널만 들어온다

서버는 비밀번호 로그인을 받지 않는다. **공개키를 등록한 컴퓨터만** SSH로 접속해 배포 명령을 칠 수 있다.

| | |
|---|---|
| 비밀키 `id_ed25519` | 내 컴퓨터에만 둔다. 절대 남에게 주지 않는다 |
| 공개키 `id_ed25519.pub` | 서버 `~/.ssh/authorized_keys`에 한 줄씩 등록한다 |

```powershell
# 내 PC (한 번). 이미 있으면 건너뛴다
ssh-keygen -t ed25519 -C "내이름-PC"
```

- 인스턴스를 만들 때 「Key pair」에 내 공개키를 가져오기(Import)로 등록하면 첫 열쇠가 들어간다.
- 팀원을 추가할 때: 팀원의 `.pub` 한 줄을 받아 서버에서 `echo "<공개키 한 줄>" >> ~/.ssh/authorized_keys`.
- 뺄 때: 그 줄을 지운다.
- Ubuntu EC2는 기본이 비밀번호 로그인 꺼짐이다. 확인: `sudo sshd -T | grep -i passwordauthentication` → `no`.

## 2. 인스턴스 (콘솔, 한 번)

| 항목 | 값 |
|---|---|
| 리전 | 서울 `ap-northeast-2` |
| 종류 | `t4g.small`(ARM, 메모리 2 GB) (가정). 서버에서 직접 빌드하므로 메모리 1 GB 종류면 3절의 스왑을 만든다 |
| OS | Ubuntu 24.04 LTS |
| 디스크 | 8 GB gp3 → .NET SDK 때문에 **16 GB** 권장 (가정) |
| Key pair | 1절의 내 공개키 |
| 보안 그룹 인바운드 | `22/tcp`: 열쇠 인증만 받으므로 어디서나 / 더 막으려면 내 IP만 (가정: 어디서나). `5000/tcp`: 0.0.0.0/0 (게임 접속) |
| 종료 동작 | 「Shutdown behavior: Stop」 |

**주소 고정**: 정지했다 켜면 공인 IP가 바뀐다. Elastic IP를 붙이면 `ws://<Elastic IP>:5000/room`이 고정된다. 공인 IPv4는 시간당 요금이 붙으므로 비용에 넣는다(인스턴스를 꺼도 붙는다).

## 3. 서버 준비 (SSH, 한 번)

```bash
ssh ubuntu@<주소>

# .NET 10 SDK (빌드를 서버에서 하므로 런타임이 아니라 SDK)
# Ubuntu 24.04는 기본 저장소(noble-updates)에 .NET 10이 있다. PPA는 필요 없다 (2026-12-06 실제 설치: 10.0.115)
sudo apt update && sudo apt install -y git dotnet-sdk-10.0
dotnet --version

# 메모리 1 GB 종류만: 빌드 중 메모리 부족을 막는 스왑 2 GB
sudo fallocate -l 2G /swapfile && sudo chmod 600 /swapfile && sudo mkswap /swapfile && sudo swapon /swapfile
echo '/swapfile none swap sw 0 0' | sudo tee -a /etc/fstab
```

### GitHub에서 코드 받기

레포 `KooHoo-Dev/3rd-TeamProject-HS-Server`는 공개라서 열쇠 없이 받을 수 있다. 서버는 받기만 하고 push하지 않는다.

```bash
git clone https://github.com/KooHoo-Dev/3rd-TeamProject-HS-Server.git ~/server
```

레포가 비공개로 바뀌면 서버 전용 읽기 열쇠(Deploy key)를 만들어 레포 Settings → Deploy keys에 등록하고 `git@github.com:` 주소로 바꾼다.

### 서비스 등록

```bash
sudo cp ~/server/deploy/helloserver.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable helloserver        # 부팅(EventBridge 시작) 때마다 자동 실행
chmod +x ~/server/deploy/deploy.sh
sudo ln -sf ~/server/deploy/deploy.sh /usr/local/bin/deploy   # 어디서나 `deploy`로 부른다
sudo ln -sf ~/server/deploy/logs.sh /usr/local/bin/logs       # 어디서나 `logs`로 로그를 본다
deploy                                   # 첫 배포
```

`/usr/local/bin/deploy`·`/usr/local/bin/logs`는 레포 안 `deploy.sh`·`logs.sh`를 가리키는 바로가기(심볼릭 링크)다. `git pull`로 스크립트가 바뀌어도 다시 만들 필요가 없다.

## 4. 배포 (매번)

```bash
# 내 PC
git push

# 서버 터미널 (ssh ubuntu@<주소>)
deploy                          # main 브랜치
deploy feature/aws-admission    # 다른 브랜치 시험
```

끝나면 이렇게 나온다.

```
-- 소스 받기 (main)
   1a2b3c4 Feat: ...
-- 빌드
-- 재시작

[OK] 실행 중 - ws://<공인 IP>:5000/room
{"IsOpen":true,"Connections":0,"MaxConnections":16,"Waiting":0,"CloseAt":null}
```

로그: 터미널 탭을 하나 더 열어 `logs`를 띄워 두면 `들어옴`이 실시간으로 보인다. 실시간 모드는 Ctrl+C로 끝낸다.

| 명령 | 보는 것 |
|---|---|
| `logs` | 전체 로그 실시간 (`journalctl -u helloserver -f -o cat`) |
| `logs snap` | 스냅샷 줄만: 전달 횟수·평균 크기(B)·송신량(KB/s) |
| `logs room` | 들어옴·나감, 방 열기·지우기·폭파·만료·거부 |
| `logs err` | 최근 200줄의 예외·오류 줄만 보고 끝난다 |

| 나오는 말 | 뜻 |
|---|---|
| `Not possible to fast-forward` | 서버 폴더에서 파일을 직접 고쳤다. `git -C ~/server status`로 보고 되돌린다. 서버에서는 코드를 고치지 않는다 |
| `Repository not found` (git) | 레포가 비공개로 바뀌었다. 3절 Deploy key |
| `[X] 서버가 뜨지 않았다` | `logs err`(또는 `journalctl -u helloserver -n 50`)의 예외를 본다 |

## 5. 서버 설정값 (`appsettings.json` → `Server:`)

| 키 | 기본값 | 뜻 |
|---|---|---|
| `MaxConnections` | 16 (가정: 방 4개 × 4명) | 서버 전체 동시 접속. 넘으면 대기열(`queued`) |
| `DailyCloseTime` | `""` (꺼짐) | 매일 꺼지는 시각. 운영 서버는 `"00:00"`(`appsettings.Production.json`) |
| `TimeZone` | `Asia/Seoul` | `DailyCloseTime`의 기준 시간대 |
| `CloseNoticeMinutes` | 10 | 종료 몇 분 전에 예고(`serverClosing`)하고 새 입장을 막을지 |

운영 값은 `HelloServer/appsettings.Production.json`에 적어 커밋한다(서비스가 `DOTNET_ENVIRONMENT=Production`으로 실행). **`DailyCloseTime`은 6절 정지 일정과 같아야 한다.**

## 6. 운영 시간 — EventBridge Scheduler (콘솔, 한 번)

| 일정 | cron (시간대 Asia/Seoul) | 대상 |
|---|---|---|
| `wgo-start` | `cron(0 8 * * ? *)` | 「EC2 StartInstances」, 인스턴스 ID |
| `wgo-stop` | `cron(0 0 * * ? *)` | 「EC2 StopInstances」, 인스턴스 ID |

콘솔이 실행 역할(IAM role)을 만들어 준다. 켜질 때 `helloserver`는 마지막으로 배포한 빌드로 자동 실행된다(다시 배포할 필요 없음).

## 7. 비용 상한 — AWS Budgets (콘솔, 한 번)

1. 「Billing → Budgets → Create budget → Cost budget」, 월 예산 15 USD.
   - 어림 비용(서울 온디맨드): 고정비(공인 IPv4 약 3.65 + 16 GB 디스크 약 1.5) 약 5 USD + `t4g.small` 하루 16시간 약 10 USD. 첫 달 「Bills」로 실제 금액을 확인하고 운영 시간을 조정한다.
2. 알림: 실제 비용 80%, 100%에 메일.
3. 「Budget actions」: 100%에서 「Stop EC2 instances」, 대상 인스턴스 선택. 콘솔 안내대로 실행 역할을 만든다.

예산 정지는 예고 없이 온다. 서버는 SIGTERM을 받으면 남은 0초를 알리고 끝내므로 클라이언트는 메인 메뉴로 돌아간다.

## 8. 확인 목록

- [ ] 등록 안 한 컴퓨터에서 `ssh ubuntu@<주소>` → `Permission denied (publickey)`
- [ ] `deploy` → `[OK]`와 `ws://` 주소
- [ ] Unity `RoomClient.url`을 그 주소로 바꾸고 두 대로 입장·플레이·퇴장
- [ ] `MaxConnections: 1`로 배포 → 두 번째 접속이 메인 메뉴에서 「대기 1번째…」 → 첫 번째가 나가면 입장
- [ ] `DailyCloseTime`을 몇 분 뒤로 두고 배포 → 게임 화면 「서버 종료까지 m:ss」 → 종료 뒤 메인 메뉴
- [ ] `sudo systemctl stop helloserver` → 클라이언트가 메인 메뉴로
- [ ] EventBridge 정지·시작 뒤 `curl http://<주소>:5000/status`
- [ ] Budgets 알림 메일 수신(예산을 잠시 낮춰 확인)
