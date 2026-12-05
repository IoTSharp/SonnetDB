# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | light |
| Status | passing |
| Pass rate | 100% |
| Scenarios | 24 passed / 27 skipped / 0 failed / 51 total |
| Warning-only performance scenarios | 2 |
| Commit | 0ff17760350b61be266d4a6e740b0506a70b04c5 |
| GitHub run | 47508816480 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|
| analytics-5fe954b2 | 0 | 5 | 0 | 5 |
| document-50728c37 | 0 | 5 | 0 | 5 |
| fulltext-2bf388e9 | 0 | 6 | 0 | 6 |
| graph-7c07636e | 1 | 0 | 0 | 1 |
| kv-da60832e | 5 | 0 | 0 | 5 |
| mq-9f715d21 | 5 | 0 | 0 | 5 |
| object-87bc56f7 | 5 | 0 | 0 | 5 |
| relational-9613b1a6 | 8 | 1 | 0 | 9 |
| tsdb-4996d0da | 0 | 7 | 0 | 7 |
| vector-9ff9f20b | 0 | 3 | 0 | 3 |

## Gate Failures

No capability, reliability, or accuracy gate failures.

## Performance Warnings

| Suite | Scenario | Note |
|---|---|---|
| analytics-5fe954b2 | groupby_time_1b_rows_wallclock | performance metrics are warning only |
| analytics-5fe954b2 | columnar_compression_ratio | performance metrics are warning only |
