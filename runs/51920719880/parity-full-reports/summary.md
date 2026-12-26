# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | full |
| Status | passing |
| Pass rate | 100% |
| Scenarios | 49 passed / 2 skipped / 0 failed / 51 total |
| Warning-only performance scenarios | 2 |
| Commit | 8cfa019d47eabb26ed48464409a5304166e86a2a |
| GitHub run | 51920719880 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|
| analytics-98c3a830 | 5 | 0 | 0 | 5 |
| document-ebaa10a5 | 5 | 0 | 0 | 5 |
| fulltext-468a2a27 | 6 | 0 | 0 | 6 |
| graph-a9cfd58c | 1 | 0 | 0 | 1 |
| kv-f1c46150 | 5 | 0 | 0 | 5 |
| mq-a0cbfa59 | 5 | 0 | 0 | 5 |
| object-f2239f72 | 5 | 0 | 0 | 5 |
| relational-2b167fc9 | 8 | 1 | 0 | 9 |
| tsdb-1a64530a | 6 | 1 | 0 | 7 |
| vector-db1440bf | 3 | 0 | 0 | 3 |

## Gate Failures

No capability, reliability, or accuracy gate failures.

## Performance Warnings

| Suite | Scenario | Note |
|---|---|---|
| analytics-98c3a830 | groupby_time_1b_rows_wallclock | performance metrics are warning only |
| analytics-98c3a830 | columnar_compression_ratio | performance metrics are warning only |
