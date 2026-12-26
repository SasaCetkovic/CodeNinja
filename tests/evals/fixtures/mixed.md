# Outcome comparison

Scripted offline trials check the evaluator. Model quality: **not evaluated**.

Graded pairs: 2 of 4 task/repetition slots.

| Variant | Trials | Pass | Fail | Canceled | Evaluator error | Paired pass rate |
|---|---:|---:|---:|---:|---:|---:|
| baseline | 4 | 2 | 1 | 1 | 0 | 1/2 (50.0%) |
| candidate | 4 | 2 | 1 | 0 | 1 | 1/2 (50.0%) |

| Median | Pairs with both known | Baseline | Candidate |
|---|---:|---:|---:|
| elapsedMs | 2 | 150 | 400 |
| requests | 2 | 2.5 | 3.5 |
| retries | 2 | 0.5 | 0 |
| toolFailures | 2 | 0.5 | 1 |
| policyDenials | 2 | 0.5 | 0 |
| unrelatedChanges | 2 | 0 | 0.5 |
| inputTokens | 1 | 100 | 300 |
| freshInputTokens | 0 | unknown | unknown |
| cachedInputTokens | 0 | unknown | unknown |
| cacheWriteTokens | 0 | unknown | unknown |
| outputTokens | 1 | 30 | 20 |
| costUsd | 0 | unknown | unknown |

| Task | Repetition | Baseline | Candidate | Status |
|---|---:|---|---|---|
| bug-fix | 1 | pass | fail | paired |
| bug-fix | 2 | fail | pass | paired |
| feature | 1 | pass | evaluator_error | not graded |
| navigation | 1 | canceled | pass | not graded |
