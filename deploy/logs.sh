#!/usr/bin/env bash
# WGO HelloServer 로그 보기. 서버(EC2)에 SSH로 접속한 터미널에서 실행한다.
#   ~/server/deploy/logs.sh          전체 로그를 실시간으로 따라간다
#   ~/server/deploy/logs.sh snap     스냅샷 크기·송신량 줄만 (평균 B, 송신 KB/s)
#   ~/server/deploy/logs.sh room     들어옴·나감·방 열기/지우기/거부 줄만
#   ~/server/deploy/logs.sh err      최근 로그에서 예외·오류 줄만 보고 끝낸다
# 실시간 모드는 Ctrl+C로 끝낸다.
set -euo pipefail

main() {
    local service="helloserver"
    local mode="${1:-all}"
    local recent_lines=200    # err 모드에서 거슬러 볼 줄 수

    # -o cat: 날짜·호스트 머리말 없이 서버가 찍은 글만 보여 준다.
    case "$mode" in
        all)
            journalctl -u "$service" -f -o cat
            ;;
        snap)
            journalctl -u "$service" -f -o cat | grep --line-buffered "Snapshot Broadcast"
            ;;
        room)
            journalctl -u "$service" -f -o cat | grep --line-buffered -E "들어옴|나감|방을 열었다|방을 지움|방 폭파|방 만료|Rejected"
            ;;
        err)
            journalctl -u "$service" -n "$recent_lines" -o cat | grep -i -E "exception|error|fail|unhandled" || echo "최근 ${recent_lines}줄에 예외·오류 없음"
            ;;
        *)
            echo "모드: all(기본) | snap | room | err"
            return 1
            ;;
    esac
}

main "$@"
