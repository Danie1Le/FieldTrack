# The Ask grader reads only the final line of an answer

`bench ask` tells the agent to end every answer with one line, `ANSWER: <value>`, and grades that line alone. An answer without it is wrong, and the result counts it in `finalLineMissing`. This replaces the prose fallback in spec #182 and #187, under which the grader would also accept the value anywhere in the answer's text.

We dropped the fallback in the #187 review (commit d07c48e) because it graded too generously: a number within tolerance, or an expected name as a whole word, can appear in prose that gives the wrong answer, such as a list of every Asset. The final line is unambiguous, and the result reports how often a model leaves it out.

## Consequences

- Accuracy is stricter than the spec's wording. A correct value written only in prose scores as wrong: 9 of qwen3:8b's 50 agent answers in `bench/results/ask-20261130T003747Z.json` lacked the line (`finalLineMissing`).
- Following the format is part of the score: a model that reasons well but drops the line loses points for it. gpt-5-mini dropped it in none of its 50 answers (`bench/results/ask-20261130T082748Z.json`).
