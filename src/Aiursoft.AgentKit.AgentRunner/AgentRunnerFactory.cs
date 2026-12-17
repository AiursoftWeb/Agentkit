namespace Aiursoft.AgentKit.AgentRunner;

/// <summary>Runtime entry point for unified AgentKit execution.</summary>
public static class AgentRunnerFactory
{
    public static IResumableAgentRunner CreateBounded(IAgentModelClient model) => new BoundedAgentRunner(model);
}
