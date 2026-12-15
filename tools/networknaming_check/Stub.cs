namespace Civil3DMcpPlugin;

/// <summary>The plugin's error type (PluginRuntime.cs) for the offline check of NetworkSpecExpand.cs.</summary>
public sealed class JsonRpcDispatchException : Exception
{
  public JsonRpcDispatchException(string code, string message) : base(message) => Code = code;
  public string Code { get; }
}
