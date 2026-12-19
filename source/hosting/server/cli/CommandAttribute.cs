namespace Urd.Server;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class CommandAttribute(string path, string summary) : Attribute {
  internal string Path => path;
  internal string Summary => summary;
  public bool ChangesProfile { get; init; }
}
