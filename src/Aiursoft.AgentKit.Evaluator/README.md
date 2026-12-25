# Aiursoft.AgentKit.Evaluator

A deterministic, domain-neutral evaluation engine and reporting toolkit for observed agent behavior.

It evaluates assertions against tool traces, JSON state, text responses, and iteration counts, captures structured thinking blocks, token usage, and terminal outcomes from `AgentRunResult`, and provides reusable reporting primitives under `Aiursoft.AgentKit.Evaluator.Reporting` (JSON/HTML diagnostic report rendering with execution traces, candidate summary statistics, git metadata resolution, and atomic run directory reservation).

It does not seed applications, provide a model transport, define a scenario fixture schema, or know about boards, cards, users, authorization, web hosting, or credentials.

Consumers define their own case fixtures, evidence capture, dimensions, weights, configuration loading, and model clients.
