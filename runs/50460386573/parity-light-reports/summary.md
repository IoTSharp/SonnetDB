# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | light |
| Status | passing |
| Pass rate | 100% |
| Scenarios | 24 passed / 27 skipped / 0 failed / 51 total |
| Warning-only performance scenarios | 2 |
| Commit | 9f48ac92bd96209f3c02207b08eff195211dfa90 |
| GitHub run | 50460386573 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|
| analytics-5265e007 | 0 | 5 | 0 | 5 |
| document-92b7a6ce | 0 | 5 | 0 | 5 |
| fulltext-9f60dc0f | 0 | 6 | 0 | 6 |
| graph-fa2de978 | 1 | 0 | 0 | 1 |
| kv-67c9b955 | 5 | 0 | 0 | 5 |
| mq-4043541d | 5 | 0 | 0 | 5 |
| object-dde83a94 | 5 | 0 | 0 | 5 |
| relational-6a76a3da | 8 | 1 | 0 | 9 |
| tsdb-f065ea80 | 0 | 7 | 0 | 7 |
| vector-a5484f20 | 0 | 3 | 0 | 3 |

## Gate Failures

No capability, reliability, or accuracy gate failures.

## Performance Warnings

| Suite | Scenario | Note |
|---|---|---|
| analytics-5265e007 | groupby_time_1b_rows_wallclock | performance metrics are warning only |
| analytics-5265e007 | columnar_compression_ratio | performance metrics are warning only |
