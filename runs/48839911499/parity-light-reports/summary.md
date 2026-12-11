# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | light |
| Status | passing |
| Pass rate | 100% |
| Scenarios | 24 passed / 27 skipped / 0 failed / 51 total |
| Warning-only performance scenarios | 2 |
| Commit | 75d297297a375a32c04e74c72eba698e49734730 |
| GitHub run | 48839911499 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|
| analytics-8a33085b | 0 | 5 | 0 | 5 |
| document-c44038e0 | 0 | 5 | 0 | 5 |
| fulltext-358f24f1 | 0 | 6 | 0 | 6 |
| graph-634e58cf | 1 | 0 | 0 | 1 |
| kv-fcf2ff13 | 5 | 0 | 0 | 5 |
| mq-c61f9a97 | 5 | 0 | 0 | 5 |
| object-bd313f2b | 5 | 0 | 0 | 5 |
| relational-fcb9af8b | 8 | 1 | 0 | 9 |
| tsdb-829feb4d | 0 | 7 | 0 | 7 |
| vector-da1b9c92 | 0 | 3 | 0 | 3 |

## Gate Failures

No capability, reliability, or accuracy gate failures.

## Performance Warnings

| Suite | Scenario | Note |
|---|---|---|
| analytics-8a33085b | groupby_time_1b_rows_wallclock | performance metrics are warning only |
| analytics-8a33085b | columnar_compression_ratio | performance metrics are warning only |
