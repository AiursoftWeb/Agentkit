# Aiursoft.AgentKit.AgentRunner

Runtime package for AgentKit applications.

It depends on `Aiursoft.AgentKit` contracts and provides the unified `BoundedAgentRunner` (`IResumableAgentRunner`, created via `AgentRunnerFactory.CreateBounded`). Configure `ApprovalBatchMode.Atomic` for atomic tool batches or `ApprovalBatchMode.Checkpointed` for hosts that pause individual tool calls into an immutable `AgentRunCheckpoint` and resume via `ResolveAsync`, combined orthogonally with `MaxConcurrency`, `Approver`, `Observer`, and `OnModelException`.

Model providers, MCP integration, authorization, queues, persistence, approval UI, and application-specific policy remain separate adapters.
