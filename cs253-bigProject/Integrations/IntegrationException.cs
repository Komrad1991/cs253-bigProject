namespace TelegramMailMcp.Integrations;

/// <summary>A sanitized failure that is safe to return to the model as a tool error.</summary>
public sealed class IntegrationException(string message) : Exception(message);
