#!/usr/bin/env bash
# Linux twin of llm-tunnel.ps1, run by the systemd user unit bulbschat-llm-tunnel.service.
# Starts pc_stats.py and keeps a reverse SSH tunnel so node2's /llm pages reach this PC's Ollama (11434)
# and stats (11435) on node2's 127.0.0.1 only. Outbound SSH only, no firewall change.
cd "$(dirname "$0")" || exit 1
python3 pc_stats.py &   # systemd stops it together with this script

while true; do
    # node2's sshd never drops dead clients; free a forward left by a crashed or suspended session first.
    ssh -o BatchMode=yes -o ConnectTimeout=10 aurora 'sudo -n fuser -k -n tcp 11434 11435 >/dev/null 2>&1; true'
    ssh -N -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ServerAliveCountMax=2 \
        -R 127.0.0.1:11434:127.0.0.1:11434 -R 127.0.0.1:11435:127.0.0.1:11435 aurora
    sleep 10
done
