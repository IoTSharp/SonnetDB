# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | light |
| Status | passing |
| Pass rate | 100% |
| Scenarios | 24 passed / 27 skipped / 0 failed / 51 total |
| Warning-only performance scenarios | 2 |
| Commit | 8cfa019d47eabb26ed48464409a5304166e86a2a |
| GitHub run | 51920719880 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|
| analytics-fb32c2d6 | 0 | 5 | 0 | 5 |
| document-dfdc1a8a | 0 | 5 | 0 | 5 |
| fulltext-259461b0 | 0 | 6 | 0 | 6 |
| graph-6dde8a69 | 1 | 0 | 0 | 1 |
| kv-f0fd43d5 | 5 | 0 | 0 | 5 |
| mq-c2abe591 | 5 | 0 | 0 | 5 |
| object-a4f3c0b5 | 5 | 0 | 0 | 5 |
| relational-a53b6c81 | 8 | 1 | 0 | 9 |
| tsdb-afa3cf9f | 0 | 7 | 0 | 7 |
| vector-13154c8b | 0 | 3 | 0 | 3 |

## Gate Failures

No capability, reliability, or accuracy gate failures.

## Performance Warnings

| Suite | Scenario | Note |
|---|---|---|
| analytics-fb32c2d6 | groupby_time_1b_rows_wallclock | performance metrics are warning only |
| analytics-fb32c2d6 | columnar_compression_ratio | performance metrics are warning only |
