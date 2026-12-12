namespace Urd.Core.Context;

// Guidance for naming a session from its first user message.
internal static class TitleGuidance {
  private const string Target = "Aim for 20 characters including spaces, using two or three descriptive words.";

  internal static readonly string System = "Name this session from its first user message. "
      + "Answer directly; don't use tools. "
      + "Read only if you can't identify the topic from that message. "
      + $"Return only a short plain-text title. {Target} No quotes, markup or explanation.";

  internal static readonly string Correction = "Invalid title. Return only a nonempty single-line title "
      + $"without surrounding whitespace. {Target}";
}
