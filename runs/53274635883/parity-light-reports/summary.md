# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | light |
| Status | failing |
| Pass rate | 0% |
| Scenarios | 0 passed / 0 skipped / 0 failed / 0 total |
| Warning-only performance scenarios | 0 |
| Commit | cbec21f8493688af923639c195859ad9979a8dd1 |
| GitHub run | 53274635883 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|

## Gate Failures

| Gate | Suite | Scenario | Gap reason | Reason |
|---|---|---|---|---|
| infrastructure | postgres | reference-execution | required_reference_not_executed | Profile 'light' requires at least one successful scenario on reference 'postgres'. |
| infrastructure | redis | reference-execution | required_reference_not_executed | Profile 'light' requires at least one successful scenario on reference 'redis'. |
| infrastructure | minio | reference-execution | required_reference_not_executed | Profile 'light' requires at least one successful scenario on reference 'minio'. |
| infrastructure | nats | reference-execution | required_reference_not_executed | Profile 'light' requires at least one successful scenario on reference 'nats'. |
| infrastructure | dotnet-build | parity-projects | build_failed | dotnet build exited with code 1 |

## Performance Warnings

No warning-only performance scenarios were reported.
