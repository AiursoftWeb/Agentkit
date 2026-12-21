# Aiursoft.AgentKit.AgentRunner

Runtime package for AgentKit applications.

It depends on `Aiursoft.AgentKit` contracts and provides the unified `BoundedAgentRunner` (`IResumableAgentRunner`, created via `AgentRunnerFactory.CreateBounded`). Configure `ApprovalBatchMode.Atomic` for atomic tool batches or `ApprovalBatchMode.Checkpointed` for hosts that pause individual tool calls into an immutable `AgentRunCheckpoint` and resume via `ResolveAsync`, combined orthogonally with `MaxConcurrency`, `Approver`, `Observer`, `OnModelException`, opt-in `AgentThinkingOptions`, token usage accounting, and opt-in `IContextCompactor` implementations (`MicroContextCompactor`, `SlidingWindowContextCompactor`, `SummarizingContextCompactor`, and `CompositeContextCompactor`).

By default, thinking overrides and automatic context compaction remain disabled (`null`) so existing hosts retain their exact behavior until they opt in.

Model providers, MCP integration, authorization, queues, persistence, approval UI, and application-specific policy remain separate adapters.
