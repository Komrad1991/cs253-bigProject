namespace TelegramMailMcp.Configuration;

/// <summary>An error in startup arguments or configuration. Messages never contain secret values.</summary>
public sealed class ConfigurationException(string message) : Exception(message);
