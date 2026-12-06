#!/usr/bin/env bash
# WGO HelloServer 배포: GitHub 최신 코드 받기 -> 빌드 -> 재시작 -> 살아 있는지 확인.
# 서버(EC2)에 SSH로 접속한 터미널에서 실행한다.  ~/server/deploy/deploy.sh
#
# 실행 중에 git pull이 이 파일을 바꿀 수 있다. bash는 파일을 읽어 가며 실행하므로
# 본문을 main 함수로 감싸 전부 읽은 뒤에 실행한다.
set -euo pipefail

main() {
    # ── 설정 ──
    local repo_dir="$HOME/server"          # git clone 한 곳
    local publish_dir="$HOME/helloserver"  # 빌드 결과. systemd가 여기서 실행한다
    local service="helloserver"
    local port=5000
    local branch="${1:-main}"              # 다른 브랜치를 시험할 때: deploy.sh feature/aws-admission

    echo "-- 소스 받기 ($branch)"
    git -C "$repo_dir" fetch --prune origin
    git -C "$repo_dir" checkout "$branch"
    git -C "$repo_dir" pull --ff-only origin "$branch"
    echo "   $(git -C "$repo_dir" log -1 --format='%h %s')"

    echo "-- 빌드"
    dotnet publish "$repo_dir/HelloServer/HelloServer.csproj" -c Release -o "$publish_dir" --nologo -v q

    echo "-- 재시작"
    sudo systemctl restart "$service"

    # 서버가 뜰 때까지 최대 10초 기다린다.
    for _ in $(seq 1 10); do
        if curl -fs "http://localhost:$port/status" > /dev/null; then
            echo
            echo "[OK] 실행 중 - ws://$(curl -fs https://checkip.amazonaws.com):$port/room"
            curl -fs "http://localhost:$port/status"; echo
            return 0
        fi
        sleep 1
    done

    echo "[X] 서버가 뜨지 않았다. 로그: journalctl -u $service -n 50"
    return 1
}

main "$@"
