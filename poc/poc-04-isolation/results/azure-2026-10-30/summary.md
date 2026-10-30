# PoC-04 results

## ws2019 — Microsoft Windows NT 10.0.17763.0, 2 vCPU

LogonUser (batch), 10 calls: median 0.7 ms, max 1.2 ms.

Notes: `SeAssignPrimaryTokenPrivilege` = privilege SeAssignPrimaryTokenPrivilege not held (error 1300); `SeIncreaseQuotaPrivilege` = privilege SeIncreaseQuotaPrivilege not held (error 1300); `appcontainer_profile_agent_slot1` = 0x800700b7; `appcontainer_profile_as_slot1` = 0x80070002; `appcontainer_profile_agent_slot2` = 0x800700b7; `appcontainer_profile_as_slot2` = 0x80070002; `appcontainer_profile_agent_slot3` = 0x800700b7; `appcontainer_profile_as_slot3` = 0x80070002; `appcontainer_profile_agent_slot4` = 0x800700b7; `appcontainer_profile_as_slot4` = 0x80070002

| Mode | Identity (user, integrity, AppContainer, privileges) |
| --- | --- |
| m0-job | arpagent, medium, False, SeAssignPrimaryTokenPrivilege, SeIncreaseQuotaPrivilege, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m1-slot | arpslot1, medium, False, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m2-slot-low | arpslot1, low, False, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m3-slot-appcontainer | failed: CreateProcess failed: error 5 (Access is denied.) |
| m4-appcontainer | arpagent, low, True, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m1-slot (service logon) | arpslot1, high, False, SeChangeNotifyPrivilege, SeImpersonatePrivilege, SeCreateGlobalPrivilege, SeIncreaseWorkingSetPrivilege |

| Mode | hello ok | hello p50 / p95 ms | prep p50 ms | end p50 ms | browser ok | browser p50 / p95 ms | browser peak MB p50 | 2 concurrent browsers p50 ms | Chromium sandbox: all UI limits / none |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| m0-job | 30/30 | 76 / 93 | 1.8 | 1.5 | 10/10 | 1581 / 1615 | 226 | 2704 | 0/3 / 3/3 |
| m1-slot | 30/30 | 77 / 98 | 2.0 | 1.9 | 10/10 | 1578 / 1592 | 226 | 2717 | 0/3 / 3/3 |
| m2-slot-low | 30/30 | 77 / 86 | 2.0 | 2.0 | 10/10 | 1585 / 1615 | 229 | 2703 | 0/3 / 3/3 |
| m3-slot-appcontainer | 0/30 | – / – | 3.5 | 2.3 | 0/10 | – / – | – | – | 0/3 / 0/3 |
| m4-appcontainer | 30/30 | 77 / 82 | 3.0 | 2.3 | 0/10 | – / – | – | – | 0/3 / 0/3 |

Attempt directories removed: 253/253; needed impersonation: 0; processes left in the job after terminate: 0.

| Mode | Outbound connections (allowed 1.1.1.1:443, not allowed 9.9.9.9:443) |
| --- | --- |
| m0-job | 1.1.1.1:443: connected, 9.9.9.9:443: connected |
| m1-slot | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |
| m2-slot-low | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |
| m3-slot-appcontainer | failed: CreateProcess failed: error 5 (Access is denied.) |
| m4-appcontainer | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |

## ws2022 — Microsoft Windows NT 10.0.20348.0, 2 vCPU

LogonUser (batch), 10 calls: median 1.0 ms, max 1.3 ms.

Notes: `SeAssignPrimaryTokenPrivilege` = privilege SeAssignPrimaryTokenPrivilege not held (error 1300); `SeIncreaseQuotaPrivilege` = privilege SeIncreaseQuotaPrivilege not held (error 1300); `appcontainer_profile_agent_slot1` = 0x800700b7; `appcontainer_profile_as_slot1` = 0x80070002; `appcontainer_profile_agent_slot2` = 0x800700b7; `appcontainer_profile_as_slot2` = 0x80070002; `appcontainer_profile_agent_slot3` = 0x800700b7; `appcontainer_profile_as_slot3` = 0x80070002; `appcontainer_profile_agent_slot4` = 0x800700b7; `appcontainer_profile_as_slot4` = 0x80070002

| Mode | Identity (user, integrity, AppContainer, privileges) |
| --- | --- |
| m0-job | arpagent, medium, False, SeAssignPrimaryTokenPrivilege, SeIncreaseQuotaPrivilege, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m1-slot | arpslot1, medium, False, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m2-slot-low | arpslot1, low, False, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m3-slot-appcontainer | failed: CreateProcess failed: error 5 (Access is denied.) |
| m4-appcontainer | arpagent, low, True, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m1-slot (service logon) | arpslot1, high, False, SeChangeNotifyPrivilege, SeImpersonatePrivilege, SeCreateGlobalPrivilege, SeIncreaseWorkingSetPrivilege |

| Mode | hello ok | hello p50 / p95 ms | prep p50 ms | end p50 ms | browser ok | browser p50 / p95 ms | browser peak MB p50 | 2 concurrent browsers p50 ms | Chromium sandbox: all UI limits / none |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| m0-job | 30/30 | 80 / 97 | 1.9 | 1.5 | 10/10 | 1174 / 1187 | 230 | 2031 | 0/3 / 3/3 |
| m1-slot | 30/30 | 81 / 106 | 2.1 | 1.9 | 10/10 | 1176 / 1185 | 229 | 1993 | 0/3 / 3/3 |
| m2-slot-low | 30/30 | 81 / 93 | 2.2 | 1.8 | 10/10 | 1180 / 1192 | 225 | 1990 | 0/3 / 3/3 |
| m3-slot-appcontainer | 0/30 | – / – | 3.2 | 2.3 | 0/10 | – / – | – | – | 0/3 / 0/3 |
| m4-appcontainer | 30/30 | 80 / 86 | 3.3 | 2.2 | 0/10 | – / – | – | – | 0/3 / 0/3 |

Attempt directories removed: 253/253; needed impersonation: 0; processes left in the job after terminate: 0.

| Mode | Outbound connections (allowed 1.1.1.1:443, not allowed 9.9.9.9:443) |
| --- | --- |
| m0-job | 1.1.1.1:443: connected, 9.9.9.9:443: connected |
| m1-slot | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |
| m2-slot-low | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |
| m3-slot-appcontainer | failed: CreateProcess failed: error 5 (Access is denied.) |
| m4-appcontainer | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |

## ws2025 — Microsoft Windows NT 10.0.26100.0, 2 vCPU

LogonUser (batch), 10 calls: median 1.5 ms, max 1.9 ms.

Notes: `SeAssignPrimaryTokenPrivilege` = privilege SeAssignPrimaryTokenPrivilege not held (error 1300); `SeIncreaseQuotaPrivilege` = privilege SeIncreaseQuotaPrivilege not held (error 1300); `appcontainer_profile_agent_slot1` = 0x800700b7; `appcontainer_profile_as_slot1` = 0x80070002; `appcontainer_profile_agent_slot2` = 0x800700b7; `appcontainer_profile_as_slot2` = 0x80070002; `appcontainer_profile_agent_slot3` = 0x800700b7; `appcontainer_profile_as_slot3` = 0x80070002; `appcontainer_profile_agent_slot4` = 0x800700b7; `appcontainer_profile_as_slot4` = 0x80070002

| Mode | Identity (user, integrity, AppContainer, privileges) |
| --- | --- |
| m0-job | arpagent, medium, False, SeAssignPrimaryTokenPrivilege, SeIncreaseQuotaPrivilege, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m1-slot | arpslot1, medium, False, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m2-slot-low | arpslot1, low, False, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m3-slot-appcontainer | failed: CreateProcess failed: error 5 (Access is denied.) |
| m4-appcontainer | arpagent, low, True, SeChangeNotifyPrivilege, SeIncreaseWorkingSetPrivilege |
| m1-slot (service logon) | arpslot1, high, False, SeChangeNotifyPrivilege, SeImpersonatePrivilege, SeCreateGlobalPrivilege, SeIncreaseWorkingSetPrivilege |

| Mode | hello ok | hello p50 / p95 ms | prep p50 ms | end p50 ms | browser ok | browser p50 / p95 ms | browser peak MB p50 | 2 concurrent browsers p50 ms | Chromium sandbox: all UI limits / none |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| m0-job | 30/30 | 77 / 89 | 2.0 | 2.0 | 10/10 | 1226 / 1237 | 222 | 2085 | 0/3 / 3/3 |
| m1-slot | 30/30 | 77 / 95 | 2.1 | 2.3 | 10/10 | 1219 / 1244 | 222 | 2040 | 0/3 / 3/3 |
| m2-slot-low | 30/30 | 77 / 92 | 2.2 | 2.3 | 10/10 | 1227 / 1250 | 222 | 2059 | 0/3 / 3/3 |
| m3-slot-appcontainer | 0/30 | – / – | 3.2 | 3.0 | 0/10 | – / – | – | – | 0/3 / 0/3 |
| m4-appcontainer | 30/30 | 77 / 89 | 3.1 | 2.8 | 0/10 | – / – | – | – | 0/3 / 0/3 |

Attempt directories removed: 253/253; needed impersonation: 0; processes left in the job after terminate: 0.

| Mode | Outbound connections (allowed 1.1.1.1:443, not allowed 9.9.9.9:443) |
| --- | --- |
| m0-job | 1.1.1.1:443: connected, 9.9.9.9:443: connected |
| m1-slot | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |
| m2-slot-low | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |
| m3-slot-appcontainer | failed: CreateProcess failed: error 5 (Access is denied.) |
| m4-appcontainer | 1.1.1.1:443: connected, 9.9.9.9:443: blocked (PermissionError: [WinError 10013] An attempt was made to acc) |

