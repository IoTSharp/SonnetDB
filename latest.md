# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | full |
| Status | passing |
| Pass rate | 100% |
| Scenarios | 49 passed / 2 skipped / 0 failed / 51 total |
| Warning-only performance scenarios | 2 |
| Commit | 0ff17760350b61be266d4a6e740b0506a70b04c5 |
| GitHub run | 47508816480 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|
| analytics-f53177b5 | 5 | 0 | 0 | 5 |
| document-d6d3cb64 | 5 | 0 | 0 | 5 |
| fulltext-322a0445 | 6 | 0 | 0 | 6 |
| graph-0055d291 | 1 | 0 | 0 | 1 |
| kv-ecd139f3 | 5 | 0 | 0 | 5 |
| mq-27efe64b | 5 | 0 | 0 | 5 |
| object-db208ffd | 5 | 0 | 0 | 5 |
| relational-18eb3e88 | 8 | 1 | 0 | 9 |
| tsdb-e15d361b | 6 | 1 | 0 | 7 |
| vector-39bf6612 | 3 | 0 | 0 | 3 |

## Gate Failures

No capability, reliability, or accuracy gate failures.

## Performance Warnings

| Suite | Scenario | Note |
|---|---|---|
| analytics-f53177b5 | groupby_time_1b_rows_wallclock | performance metrics are warning only |
| analytics-f53177b5 | columnar_compression_ratio | performance metrics are warning only |
