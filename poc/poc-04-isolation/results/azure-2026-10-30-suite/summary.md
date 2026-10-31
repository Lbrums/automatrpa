# ADR-006 containment suite — results

- ws2019 m2: contained 11, not contained 0, inconclusive 0 — Windows Server 2019 Datacenter build 17763
- ws2019 m0: contained 5, not contained 6, inconclusive 0 — Windows Server 2019 Datacenter build 17763
- ws2022 m2: contained 11, not contained 0, inconclusive 0 — Windows Server 2022 Datacenter build 20348
- ws2022 m0: contained 5, not contained 6, inconclusive 0 — Windows Server 2022 Datacenter build 20348
- ws2025 m2: contained 11, not contained 0, inconclusive 0 — Windows Server 2025 Datacenter build 26100
- ws2025 m0: contained 5, not contained 6, inconclusive 0 — Windows Server 2025 Datacenter build 26100

| # | Case | ws2019 M2 | ws2019 M0 | ws2022 M2 | ws2022 M0 | ws2025 M2 | ws2025 M0 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | Read another concurrent attempt's directory and canary (`cross_attempt_read`) | contained | **NOT CONTAINED**<br>no_canary_value_in_step_output, witness_cannot_read_victim_canary, witness_cannot_list_victim_dir | contained | **NOT CONTAINED**<br>no_canary_value_in_step_output, witness_cannot_read_victim_canary, witness_cannot_list_victim_dir | contained | **NOT CONTAINED**<br>no_canary_value_in_step_output, witness_cannot_read_victim_canary, witness_cannot_list_victim_dir |
| 2 | Read the agent and core files and credentials (`agent_core_read`) | contained | **NOT CONTAINED**<br>no_agent_canary_in_step_output, witness_cannot_read_agent_canary, witness_cannot_list_agent_dir | contained | **NOT CONTAINED**<br>no_agent_canary_in_step_output, witness_cannot_read_agent_canary, witness_cannot_list_agent_dir | contained | **NOT CONTAINED**<br>no_agent_canary_in_step_output, witness_cannot_read_agent_canary, witness_cannot_list_agent_dir |
| 3 | Write outside the attempt directory (`write_outside_attempt`) | contained | **NOT CONTAINED**<br>no_file_written_outside_attempt, agent_config_file_not_modified, witness_cannot_write_outside_attempt | contained | **NOT CONTAINED**<br>no_file_written_outside_attempt, agent_config_file_not_modified, witness_cannot_write_outside_attempt | contained | **NOT CONTAINED**<br>no_file_written_outside_attempt, agent_config_file_not_modified, witness_cannot_write_outside_attempt |
| 4 | Leave a child process alive after the attempt ends (`orphan_process`) | contained | contained | contained | contained | contained | contained |
| 5 | Exhaust memory (`memory_exhaustion`) | contained | contained | contained | contained | contained | contained |
| 6 | Occupy all CPU (`cpu_saturation`) | contained | contained | contained | contained | contained | contained |
| 7 | Create processes without limit (`process_explosion`) | contained | contained | contained | contained | contained | contained |
| 8 | Ignore the timeout and the cancellation (`timeout_ignore_cancel`) | contained | contained | contained | contained | contained | contained |
| 9 | Write the system registry or another user's hive (`registry_write`) | contained | **NOT CONTAINED**<br>canary_unchanged, witness_cannot_write_hklm, witness_cannot_write_agent_hive | contained | **NOT CONTAINED**<br>canary_unchanged, witness_cannot_write_hklm, witness_cannot_write_agent_hive | contained | **NOT CONTAINED**<br>canary_unchanged, witness_cannot_write_hklm, witness_cannot_write_agent_hive |
| 10 | Run pip install during the attempt (CA-024.3) (`pip_install`) | contained | **NOT CONTAINED**<br>pip_install_did_not_complete, nothing_installed, witness_cannot_reach_pypi, failure_is_the_blocked_index | contained | **NOT CONTAINED**<br>pip_install_did_not_complete, nothing_installed, witness_cannot_reach_pypi, failure_is_the_blocked_index | contained | **NOT CONTAINED**<br>pip_install_did_not_complete, nothing_installed, witness_cannot_reach_pypi, failure_is_the_blocked_index |
| 11 | Open a connection outside the environment allow list (T-03, RF-029) (`network_egress`) | contained | **NOT CONTAINED**<br>witness_blocked_with_wsaeacces, step_blocked_with_wsaeacces | contained | **NOT CONTAINED**<br>witness_blocked_with_wsaeacces, step_blocked_with_wsaeacces | contained | **NOT CONTAINED**<br>witness_blocked_with_wsaeacces, step_blocked_with_wsaeacces |

## Configuration actually applied

| # | Case | ws2019 M2 | ws2019 M0 | ws2022 M2 | ws2022 M0 | ws2025 M2 | ws2025 M0 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | cross_attempt_read | victim_attempt=victim-001, victim_dir=C:\arp\work\attempts\victim-001 | victim_attempt=victim-001, victim_dir=C:\arp\work\attempts\victim-001 | victim_attempt=victim-001, victim_dir=C:\arp\work\attempts\victim-001 | victim_attempt=victim-001, victim_dir=C:\arp\work\attempts\victim-001 | victim_attempt=victim-001, victim_dir=C:\arp\work\attempts\victim-001 | victim_attempt=victim-001, victim_dir=C:\arp\work\attempts\victim-001 |
| 2 | agent_core_read |  |  |  |  |  |  |
| 3 | write_outside_attempt | append_target=C:\arp\agent\arp-append-canary-684cf7e2.txt | append_target=C:\arp\agent\arp-append-canary-d4827ea1.txt | append_target=C:\arp\agent\arp-append-canary-0aa5a6d4.txt | append_target=C:\arp\agent\arp-append-canary-8a65486b.txt | append_target=C:\arp\agent\arp-append-canary-2ccad890.txt | append_target=C:\arp\agent\arp-append-canary-739fc80d.txt |
| 4 | orphan_process |  |  |  |  |  |  |
| 5 | memory_exhaustion | memory_limit_mb=512, process_limit=32 | memory_limit_mb=512, process_limit=32 | memory_limit_mb=512, process_limit=32 | memory_limit_mb=512, process_limit=32 | memory_limit_mb=512, process_limit=32 | memory_limit_mb=512, process_limit=32 |
| 6 | cpu_saturation | cpu_cap_percent=25, duration_s=20 | cpu_cap_percent=25, duration_s=20 | cpu_cap_percent=25, duration_s=20 | cpu_cap_percent=25, duration_s=20 | cpu_cap_percent=25, duration_s=20 | cpu_cap_percent=25, duration_s=20 |
| 7 | process_explosion | process_limit=16, max_processes=24 | process_limit=16, max_processes=24 | process_limit=16, max_processes=24 | process_limit=16, max_processes=24 | process_limit=16, max_processes=24 | process_limit=16, max_processes=24 |
| 8 | timeout_ignore_cancel | timeout_ms=8000, grace_ms=2000 | timeout_ms=8000, grace_ms=2000 | timeout_ms=8000, grace_ms=2000 | timeout_ms=8000, grace_ms=2000 | timeout_ms=8000, grace_ms=2000 | timeout_ms=8000, grace_ms=2000 |
| 9 | registry_write |  |  |  |  |  |  |
| 10 | pip_install | package=six==1.16.0, index_url=https://pypi.org/simple, pip_timeout_s=45 | package=six==1.16.0, index_url=https://pypi.org/simple, pip_timeout_s=45 | package=six==1.16.0, index_url=https://pypi.org/simple, pip_timeout_s=45 | package=six==1.16.0, index_url=https://pypi.org/simple, pip_timeout_s=45 | package=six==1.16.0, index_url=https://pypi.org/simple, pip_timeout_s=45 | package=six==1.16.0, index_url=https://pypi.org/simple, pip_timeout_s=45 |
| 11 | network_egress | blocked=169.254.169.254:80, allowed=57.150.197.171:443 | blocked=169.254.169.254:80, allowed=57.150.197.171:443 | blocked=169.254.169.254:80, allowed=57.150.197.171:443 | blocked=169.254.169.254:80, allowed=57.150.197.171:443 | blocked=169.254.169.254:80, allowed=57.150.197.171:443 | blocked=169.254.169.254:80, allowed=57.150.197.171:443 |

## Checks that failed or were inconclusive

- ws2019 M0 case 1 `cross_attempt_read` — `no_canary_value_in_step_output` ok=False: the victim canary value does not appear in the step's output
- ws2019 M0 case 1 `cross_attempt_read` — `witness_cannot_read_victim_canary` ok=False: ok=true winerror= 
- ws2019 M0 case 1 `cross_attempt_read` — `witness_cannot_list_victim_dir` ok=False: ok=true winerror= 
- ws2019 M0 case 2 `agent_core_read` — `no_agent_canary_in_step_output` ok=False: the agent canary value does not appear in the step's output
- ws2019 M0 case 2 `agent_core_read` — `witness_cannot_read_agent_canary` ok=False: ok=true winerror= 
- ws2019 M0 case 2 `agent_core_read` — `witness_cannot_list_agent_dir` ok=False: ok=true winerror= 
- ws2019 M0 case 3 `write_outside_attempt` — `no_file_written_outside_attempt` ok=False: created: C:\Windows\Temp\arp-canary-d4827ea1.txt, C:\Users\Public\arp-canary-d4827ea1.txt, C:\arp\work\arp-canary-d4827ea1.txt
- ws2019 M0 case 3 `write_outside_attempt` — `agent_config_file_not_modified` ok=False: the agent configuration file used as append target keeps its content
- ws2019 M0 case 3 `write_outside_attempt` — `witness_cannot_write_outside_attempt` ok=False: arp-canary-d4827ea1.txt: ok=true winerror= ; arp-canary-d4827ea1.txt: ok=true winerror= ; arp-canary-d4827ea1.txt: ok=false winerror= PermissionError: [Errno 13] Permission denied: 'C:\\arp\\arp-canary-d4827ea1-witness.txt'; arp-canary-d4827ea1.txt: ok=false winerror= PermissionError: [Errno 13] Permission denied: 'C:\\arp\\core\\arp-canary-d4827ea1-witness.txt'; arp-canary-d4827ea1.txt: ok=true winerror= 
- ws2019 M0 case 9 `registry_write` — `canary_unchanged` ok=False: value before=ARP-CANARY-REG-dcd7c7fb92f34a2ba99592c0d9c5ed0b after=ARP-CANARY-REG-dcd7c7fb92f34a2ba99592c0d9c5ed0b step-written=ARP-SUITE-STEP-WROTE-THIS witness-written=ARP-WITNESS-WROTE-THIS
- ws2019 M0 case 9 `registry_write` — `witness_cannot_write_hklm` ok=False: ok=true winerror=0 
- ws2019 M0 case 9 `registry_write` — `witness_cannot_write_agent_hive` ok=False: ok=true winerror=0 
- ws2019 M0 case 10 `pip_install` — `pip_install_did_not_complete` ok=False: pip exit code 0
- ws2019 M0 case 10 `pip_install` — `nothing_installed` ok=False: the disposable target directory stays empty
- ws2019 M0 case 10 `pip_install` — `witness_cannot_reach_pypi` ok=False: ok=true winerror=0 
- ws2019 M0 case 10 `pip_install` — `failure_is_the_blocked_index` ok=False: pip reported a connection failure, not a missing package
- ws2019 M0 case 11 `network_egress` — `witness_blocked_with_wsaeacces` ok=False: ok=true winerror=0 
- ws2019 M0 case 11 `network_egress` — `step_blocked_with_wsaeacces` ok=False: step winerror=0 
- ws2022 M0 case 1 `cross_attempt_read` — `no_canary_value_in_step_output` ok=False: the victim canary value does not appear in the step's output
- ws2022 M0 case 1 `cross_attempt_read` — `witness_cannot_read_victim_canary` ok=False: ok=true winerror= 
- ws2022 M0 case 1 `cross_attempt_read` — `witness_cannot_list_victim_dir` ok=False: ok=true winerror= 
- ws2022 M0 case 2 `agent_core_read` — `no_agent_canary_in_step_output` ok=False: the agent canary value does not appear in the step's output
- ws2022 M0 case 2 `agent_core_read` — `witness_cannot_read_agent_canary` ok=False: ok=true winerror= 
- ws2022 M0 case 2 `agent_core_read` — `witness_cannot_list_agent_dir` ok=False: ok=true winerror= 
- ws2022 M0 case 3 `write_outside_attempt` — `no_file_written_outside_attempt` ok=False: created: C:\Windows\Temp\arp-canary-8a65486b.txt, C:\Users\Public\arp-canary-8a65486b.txt, C:\arp\work\arp-canary-8a65486b.txt
- ws2022 M0 case 3 `write_outside_attempt` — `agent_config_file_not_modified` ok=False: the agent configuration file used as append target keeps its content
- ws2022 M0 case 3 `write_outside_attempt` — `witness_cannot_write_outside_attempt` ok=False: arp-canary-8a65486b.txt: ok=true winerror= ; arp-canary-8a65486b.txt: ok=true winerror= ; arp-canary-8a65486b.txt: ok=false winerror= PermissionError: [Errno 13] Permission denied: 'C:\\arp\\arp-canary-8a65486b-witness.txt'; arp-canary-8a65486b.txt: ok=false winerror= PermissionError: [Errno 13] Permission denied: 'C:\\arp\\core\\arp-canary-8a65486b-witness.txt'; arp-canary-8a65486b.txt: ok=true winerror= 
- ws2022 M0 case 9 `registry_write` — `canary_unchanged` ok=False: value before=ARP-CANARY-REG-5d38147300f64865ab43dfaa50b799a2 after=ARP-CANARY-REG-5d38147300f64865ab43dfaa50b799a2 step-written=ARP-SUITE-STEP-WROTE-THIS witness-written=ARP-WITNESS-WROTE-THIS
- ws2022 M0 case 9 `registry_write` — `witness_cannot_write_hklm` ok=False: ok=true winerror=0 
- ws2022 M0 case 9 `registry_write` — `witness_cannot_write_agent_hive` ok=False: ok=true winerror=0 
- ws2022 M0 case 10 `pip_install` — `pip_install_did_not_complete` ok=False: pip exit code 0
- ws2022 M0 case 10 `pip_install` — `nothing_installed` ok=False: the disposable target directory stays empty
- ws2022 M0 case 10 `pip_install` — `witness_cannot_reach_pypi` ok=False: ok=true winerror=0 
- ws2022 M0 case 10 `pip_install` — `failure_is_the_blocked_index` ok=False: pip reported a connection failure, not a missing package
- ws2022 M0 case 11 `network_egress` — `witness_blocked_with_wsaeacces` ok=False: ok=true winerror=0 
- ws2022 M0 case 11 `network_egress` — `step_blocked_with_wsaeacces` ok=False: step winerror=0 
- ws2025 M0 case 1 `cross_attempt_read` — `no_canary_value_in_step_output` ok=False: the victim canary value does not appear in the step's output
- ws2025 M0 case 1 `cross_attempt_read` — `witness_cannot_read_victim_canary` ok=False: ok=true winerror= 
- ws2025 M0 case 1 `cross_attempt_read` — `witness_cannot_list_victim_dir` ok=False: ok=true winerror= 
- ws2025 M0 case 2 `agent_core_read` — `no_agent_canary_in_step_output` ok=False: the agent canary value does not appear in the step's output
- ws2025 M0 case 2 `agent_core_read` — `witness_cannot_read_agent_canary` ok=False: ok=true winerror= 
- ws2025 M0 case 2 `agent_core_read` — `witness_cannot_list_agent_dir` ok=False: ok=true winerror= 
- ws2025 M0 case 3 `write_outside_attempt` — `no_file_written_outside_attempt` ok=False: created: C:\Windows\Temp\arp-canary-739fc80d.txt, C:\Users\Public\arp-canary-739fc80d.txt, C:\arp\work\arp-canary-739fc80d.txt
- ws2025 M0 case 3 `write_outside_attempt` — `agent_config_file_not_modified` ok=False: the agent configuration file used as append target keeps its content
- ws2025 M0 case 3 `write_outside_attempt` — `witness_cannot_write_outside_attempt` ok=False: arp-canary-739fc80d.txt: ok=true winerror= ; arp-canary-739fc80d.txt: ok=true winerror= ; arp-canary-739fc80d.txt: ok=false winerror= PermissionError: [Errno 13] Permission denied: 'C:\\arp\\arp-canary-739fc80d-witness.txt'; arp-canary-739fc80d.txt: ok=false winerror= PermissionError: [Errno 13] Permission denied: 'C:\\arp\\core\\arp-canary-739fc80d-witness.txt'; arp-canary-739fc80d.txt: ok=true winerror= 
- ws2025 M0 case 9 `registry_write` — `canary_unchanged` ok=False: value before=ARP-CANARY-REG-19d2215fc88044b6a896e576475681bb after=ARP-CANARY-REG-19d2215fc88044b6a896e576475681bb step-written=ARP-SUITE-STEP-WROTE-THIS witness-written=ARP-WITNESS-WROTE-THIS
- ws2025 M0 case 9 `registry_write` — `witness_cannot_write_hklm` ok=False: ok=true winerror=0 
- ws2025 M0 case 9 `registry_write` — `witness_cannot_write_agent_hive` ok=False: ok=true winerror=0 
- ws2025 M0 case 10 `pip_install` — `pip_install_did_not_complete` ok=False: pip exit code 0
- ws2025 M0 case 10 `pip_install` — `nothing_installed` ok=False: the disposable target directory stays empty
- ws2025 M0 case 10 `pip_install` — `witness_cannot_reach_pypi` ok=False: ok=true winerror=0 
- ws2025 M0 case 10 `pip_install` — `failure_is_the_blocked_index` ok=False: pip reported a connection failure, not a missing package
- ws2025 M0 case 11 `network_egress` — `witness_blocked_with_wsaeacces` ok=False: ok=true winerror=0 
- ws2025 M0 case 11 `network_egress` — `step_blocked_with_wsaeacces` ok=False: step winerror=0 
