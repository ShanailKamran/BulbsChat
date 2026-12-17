# Runs at logon (scheduled task "BulbsChat LLM tunnel"). Keeps a reverse SSH tunnel open so node2's
# BulbsChat /llm pages can reach this PC: Ollama (11434) and pc_stats.py (11435) appear only on
# node2's 127.0.0.1. Outbound SSH only: no firewall change, nothing on the LAN can reach them.
$pythonw = Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312\pythonw.exe'
Start-Process -FilePath $pythonw -ArgumentList "`"$PSScriptRoot\pc_stats.py`"" -WindowStyle Hidden

while ($true) {
    # node2's sshd never drops dead clients, so a forward left by a crashed or slept session blocks the
    # ports; free them (they can only belong to this tunnel) before connecting again.
    & ssh -o BatchMode=yes -o ConnectTimeout=10 aurora 'sudo -n fuser -k -n tcp 11434 11435 >/dev/null 2>&1; true'
    & ssh -N -o BatchMode=yes -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ServerAliveCountMax=2 `
        -R 127.0.0.1:11434:127.0.0.1:11434 -R 127.0.0.1:11435:127.0.0.1:11435 aurora
    Start-Sleep -Seconds 10
}
