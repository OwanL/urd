using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using System.Reflection;
using System.Text.Json;

namespace Urd.Server;

// One immutable grammar for offline help and server dispatch. Only explicitly marked
// methods on CLI groups are reachable; service objects are never scanned.
internal sealed class CommandCatalog {
  private readonly Command root = new("urd");
  private readonly Dictionary<Command, Handler> handlers = [];
  private static readonly ParserConfiguration parsing = new() { ResponseFileTokenReplacer = null };

  internal CommandCatalog(params Type[] groups) {
    root.Options.Add(new HelpOption("--help", "-h") { Recursive = true });
    foreach (var method in groups.SelectMany(group => group.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))) {
      if (method.GetCustomAttribute<CommandAttribute>() is not { } command)
        continue;
      Command node = root;
      foreach (string name in command.Path.Split(' ')) {
        Command? child = node.Subcommands.SingleOrDefault(c => c.Name == name);
        if (child is null) {
          child = new Command(name, CommandLine.GroupDescription(name));
          node.Subcommands.Add(child);
        }
        node = child;
      }
      node.Description = command.Summary;
      // A command such as `settings` is executable even when no subcommand is given.
      // Only help runs via InvokeAsync; the verified server calls the bound handler.
      node.SetAction(_ => 2);
      ParameterInfo[] parameters = method.GetParameters();
      foreach (var parameter in parameters)
        AddParameter(node, parameter);
      handlers.Add(node, new(command, method, parameters.SingleOrDefault(IsInput)?.ParameterType));
    }
  }

  private static bool IsInput(ParameterInfo parameter) => parameter.ParameterType == typeof(SecretInput) ||
      parameter.ParameterType.IsGenericType && parameter.ParameterType.GetGenericTypeDefinition() == typeof(JsonInput<>);

  private static string OptionName(ParameterInfo parameter) => "--" + JsonNamingPolicy.KebabCaseLower.ConvertName(parameter.Name!);

  private static void AddParameter(Command node, ParameterInfo parameter) {
    Type type = parameter.ParameterType;
    if (type == typeof(CancellationToken) || IsInput(parameter))
      return;
    string name = parameter.HasDefaultValue ? OptionName(parameter) : parameter.Name!;
    if (type == typeof(string)) Add<string?>();
    else if (type == typeof(Guid)) Add<Guid>();
    else if (type == typeof(int)) Add<int>();
    else if (type == typeof(bool)) Add<bool>();
    else throw new NotSupportedException($"Unsupported CLI parameter: {parameter}");

    void Add<T>() {
      if (parameter.HasDefaultValue)
        node.Options.Add(new Option<T>(name) { DefaultValueFactory = _ => (T)parameter.DefaultValue! });
      else
        node.Arguments.Add(new Argument<T>(name) { Arity = ArgumentArity.ExactlyOne });
    }
  }

  internal ParseResult Parse(string[] args) {
    // Only a bare, non-executable group implies help. Extra tokens must still fail validation.
    if (args is [var name] && root.Subcommands.Any(command => command.Name == name && !handlers.ContainsKey(command)))
      args = [name, "--help"];
    return root.Parse(args, parsing);
  }

  internal Handler Resolve(ParseResult parsed) {
    Command command = parsed.CommandResult.Command;
    if (parsed.Errors.Count == 0 && parsed.Action is not HelpAction && handlers.TryGetValue(command, out var handler))
      return handler;
    // System.CommandLine errors can echo rejected arguments, including accidental credentials.
    string problem = (parsed.Errors.Count == 0 ? null : parsed.Errors[0].SymbolResult) switch {
      ArgumentResult argument => $"Missing or invalid <{argument.Argument.Name}>.",
      OptionResult option => $"Missing or invalid value for {option.Option.Name}.",
      _ => "Invalid command or arguments."
    };
    throw new CliException($"{problem} See urd {PathTo(command)}--help.");
  }

  private string PathTo(Command node) => node == root ? "" : PathTo(node.Parents.OfType<Command>().Single()) + node.Name + " ";

  internal sealed record Handler(CommandAttribute Command, MethodInfo Method, Type? InputType) {
    internal async Task<object?> InvokeAsync(object[] groups, ParseResult parsed, string? input, CancellationToken cancellation) {
      if ((input is null) != (InputType is null))
        throw new CliException("Expected stdin only for commands that require it.");
      object? Argument(ParameterInfo parameter) {
        if (parameter.ParameterType == typeof(CancellationToken))
          return cancellation;
        if (parameter.ParameterType == InputType)
          return Activator.CreateInstance(InputType, input);
        return parameter.HasDefaultValue ? parsed.GetValue<object>(OptionName(parameter))
            : parsed.GetRequiredValue<object>(parameter.Name!);
      }
      object group = groups.Single(g => g.GetType() == Method.DeclaringType);
      object? result = Method.Invoke(group, Method.GetParameters().Select(Argument).ToArray());
      if (result is not Task task)
        return result;
      await task;
      return Method.ReturnType.GetProperty("Result")?.GetValue(task);
    }
  }
}
