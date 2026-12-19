# SonnetDB Parity Summary

| Field | Value |
|---|---|
| Profile | full |
| Status | passing |
| Pass rate | 100% |
| Scenarios | 49 passed / 2 skipped / 0 failed / 51 total |
| Warning-only performance scenarios | 2 |
| Commit | 9f48ac92bd96209f3c02207b08eff195211dfa90 |
| GitHub run | 50460386573 |

## Suites

| Suite | Passed | Skipped | Failed | Total |
|---|---:|---:|---:|---:|
| analytics-49c98a32 | 5 | 0 | 0 | 5 |
| document-7b1d9c3c | 5 | 0 | 0 | 5 |
| fulltext-08959559 | 6 | 0 | 0 | 6 |
| graph-5518c90e | 1 | 0 | 0 | 1 |
| kv-e275b1d9 | 5 | 0 | 0 | 5 |
| mq-76b5a390 | 5 | 0 | 0 | 5 |
| object-a9cf703a | 5 | 0 | 0 | 5 |
| relational-15e7f334 | 8 | 1 | 0 | 9 |
| tsdb-0a827a3a | 6 | 1 | 0 | 7 |
| vector-5c224d11 | 3 | 0 | 0 | 3 |

## Gate Failures

No capability, reliability, or accuracy gate failures.

## Performance Warnings

| Suite | Scenario | Note |
|---|---|---|
| analytics-49c98a32 | groupby_time_1b_rows_wallclock | performance metrics are warning only |
| analytics-49c98a32 | columnar_compression_ratio | performance metrics are warning only |
