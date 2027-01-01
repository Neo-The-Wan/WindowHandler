using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace WindowHandler;

internal readonly record struct WindowRule(WindowMatcher Matcher, List<Func<nint?, bool>> Actions);

/// <summary>Loads and validates automatic window rules from a JSON array using source-generated deserialization.</summary>
internal static partial class WindowRuleLoader
{
  /// <summary>Error sink invoked for I/O, JSON, and rule validation errors; replaceable by tests.</summary>
  internal static Action<string, string> ReportError { get; set; } = static (appName, message) =>
    MessageBox.Show(message, appName, MessageBoxButtons.OK, MessageBoxIcon.Error);

  /// <summary>
  /// Returns valid rules from <paramref name="fileName"/>; a missing file silently yields an empty list.
  /// File-level failures report an error and return empty, while invalid individual rules are reported and skipped.
  /// </summary>
  public static List<WindowRule> Load(
    string fileName,
    string appName,
    IReadOnlyDictionary<string, Func<nint?, bool>> handlers)
  {
    List<WindowRule> rules = [];
    if (!File.Exists(fileName)) return rules;

    List<WindowRuleDto?>? entries;
    try
    {
      using var stream = File.OpenRead(fileName);
      entries = JsonSerializer.Deserialize(stream, WindowRuleJsonContext.Default.ListWindowRuleDto);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
    {
      ReportError(appName, $"Failed to read '{fileName}': {ex.Message}");
      return rules;
    }

    if (entries == null)
    {
      ReportError(appName, $"Expected a JSON array of rules in '{fileName}'.");
      return rules;
    }

    for (var i = 0; i < entries.Count; i++)
      if (TryParseRule(entries[i], i + 1, fileName, appName, handlers, out var rule))
        rules.Add(rule);

    return rules;
  }

  private static bool TryParseRule(
    WindowRuleDto? entry,
    int ruleNumber,
    string fileName,
    string appName,
    IReadOnlyDictionary<string, Func<nint?, bool>> handlers,
    out WindowRule rule)
  {
    rule = default;
    if (entry == null)
    {
      ReportError(appName, $"Rule #{ruleNumber} is null in '{fileName}'.");
      return false;
    }

    if (!WindowMatcher.TryCreate(entry.Title, entry.TitleRegex, entry.Class, entry.ClassRegex, out var matcher, out var parseError) || (matcher == null))
    {
      ReportError(appName, $"Rule #{ruleNumber}: {parseError ?? "Invalid selector."}");
      return false;
    }

    if ((entry.Actions == null) || (entry.Actions.Count == 0))
    {
      ReportError(appName, $"Rule #{ruleNumber} has no actions.");
      return false;
    }

    var hasInvalidAction = false;
    List<Func<nint?, bool>> validActions = [];
    foreach (var actionName in entry.Actions)
    {
      if (!string.IsNullOrWhiteSpace(actionName) && handlers.TryGetValue(actionName, out var action))
      {
        validActions.Add(action);
      }
      else
      {
        hasInvalidAction = true;
        ReportError(appName, actionName == null
          ? $"Rule #{ruleNumber}: action cannot be null."
          : $"Rule #{ruleNumber}: invalid action '{actionName}'.");
      }
    }

    // Reject the entire rule if any action is invalid so misconfigured rules are never partially applied.
    if (hasInvalidAction || (validActions.Count == 0)) return false;

    rule = new WindowRule(matcher, validActions);
    return true;
  }

  internal sealed record WindowRuleDto(
    string? Title,
    string? TitleRegex,
    string? Class,
    string? ClassRegex,
    List<string>? Actions);

  [JsonSourceGenerationOptions(
    AllowDuplicateProperties = false,
    AllowTrailingCommas = true,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
  [JsonSerializable(typeof(List<WindowRuleDto?>))]
  private sealed partial class WindowRuleJsonContext : JsonSerializerContext;
}

internal sealed class WindowMatcher
{
  private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(100);

  private readonly string? _exactTitle;
  private readonly Regex? _titleRegex;
  private readonly string? _exactClass;
  private readonly Regex? _classRegex;

  private WindowMatcher(string? exactTitle, Regex? titleRegex, string? exactClass, Regex? classRegex)
  {
    _exactTitle = exactTitle;
    _titleRegex = titleRegex;
    _exactClass = exactClass;
    _classRegex = classRegex;
  }

  /// <summary>
  /// Builds a case-sensitive matcher requiring at least one non-empty selector and forbidding
  /// exact/regex combinations for the same field. Regexes are compiled with a 100 ms match timeout.
  /// </summary>
  public static bool TryCreate(
    string? title,
    string? titleRegexPattern,
    string? className,
    string? classRegexPattern,
    out WindowMatcher? matcher,
    out string? error)
  {
    matcher = null;
    error = null;

    if ((title == null) && (titleRegexPattern == null) && (className == null) && (classRegexPattern == null))
    {
      error = "Rule must specify at least one of 'title', 'titleRegex', 'class', or 'classRegex'.";
      return false;
    }

    if ((title != null) && (titleRegexPattern != null))
    {
      error = "Cannot combine 'title' and 'titleRegex' in the same rule.";
      return false;
    }

    if ((className != null) && (classRegexPattern != null))
    {
      error = "Cannot combine 'class' and 'classRegex' in the same rule.";
      return false;
    }

    if ((title != null) && (title.Length == 0))
    {
      error = "'title' cannot be empty.";
      return false;
    }

    if ((className != null) && (className.Length == 0))
    {
      error = "'class' cannot be empty.";
      return false;
    }

    Regex? titleRegex = null;
    Regex? classRegex = null;

    if ((titleRegexPattern != null) && !TryCompileRegex("titleRegex", titleRegexPattern, out titleRegex, out error))
      return false;

    if ((classRegexPattern != null) && !TryCompileRegex("classRegex", classRegexPattern, out classRegex, out error))
      return false;

    matcher = new WindowMatcher(title, titleRegex, className, classRegex);
    return true;
  }

  /// <summary>Evaluates all configured selectors with AND semantics using ordinal exact matching; regex timeouts return <see langword="false"/>.</summary>
  public bool IsMatch(nint hWnd, string title)
  {
    if ((_exactTitle != null) && !string.Equals(title, _exactTitle, StringComparison.Ordinal)) return false;
    if ((_titleRegex != null) && !SafeIsMatch(_titleRegex, title)) return false;
    if ((_exactClass != null) || (_classRegex != null))
    {
      var className = WindowController.GetWindowClass(hWnd);
      // Reject empty class names so permissive patterns like ".*" cannot match invalid handles.
      if (className.Length == 0) return false;
      if ((_exactClass != null) && !string.Equals(className, _exactClass, StringComparison.Ordinal)) return false;
      if ((_classRegex != null) && !SafeIsMatch(_classRegex, className)) return false;
    }

    return true;
  }

  private static bool SafeIsMatch(Regex regex, string input)
  {
    try
    {
      return regex.IsMatch(input);
    }
    catch (RegexMatchTimeoutException)
    {
      return false;
    }
  }

  private static bool TryCompileRegex(string fieldName, string pattern, out Regex? regex, out string? error)
  {
    regex = null;
    error = null;

    if (pattern.Length == 0)
    {
      error = $"'{fieldName}' cannot be empty.";
      return false;
    }

    try
    {
      regex = new Regex(pattern, RegexOptions.Compiled, RegexMatchTimeout);
      return true;
    }
    catch (ArgumentException ex)
    {
      error = $"Invalid '{fieldName}' regex '{pattern}': {ex.Message}";
      return false;
    }
  }
}
