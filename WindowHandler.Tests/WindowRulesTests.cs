using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;
using Xunit;

namespace WindowHandler.Tests;

public sealed class WindowMatcherTests
{
  [Fact]
  public void TryCreate_FailsWhenNoSelectorProvided()
  {
    var ok = WindowMatcher.TryCreate(null, null, null, null, out var matcher, out var error);

    Assert.False(ok);
    Assert.Null(matcher);
    Assert.Contains("at least one", error, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void TryCreate_FailsWhenCombiningTitleAndTitleRegex()
  {
    var ok = WindowMatcher.TryCreate("Exact", "^Regex$", null, null, out var matcher, out var error);

    Assert.False(ok);
    Assert.Null(matcher);
    Assert.Contains("Cannot combine", error, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void TryCreate_FailsWhenCombiningClassAndClassRegex()
  {
    var ok = WindowMatcher.TryCreate(null, null, "ExactClass", "^RegexClass$", out var matcher, out var error);

    Assert.False(ok);
    Assert.Null(matcher);
    Assert.Contains("Cannot combine", error, StringComparison.OrdinalIgnoreCase);
    Assert.Contains("'class'", error, StringComparison.Ordinal);
  }

  [Theory]
  [InlineData("", null, null, null, "'title' cannot be empty")]
  [InlineData(null, "", null, null, "'titleRegex' cannot be empty")]
  [InlineData(null, null, "", null, "'class' cannot be empty")]
  [InlineData(null, null, null, "", "'classRegex' cannot be empty")]
  [InlineData(null, "[invalid", null, null, "Invalid 'titleRegex'")]
  [InlineData(null, null, null, "(unclosed", "Invalid 'classRegex'")]
  public void TryCreate_FailsForEmptyOrInvalidSelectors(
    string? title,
    string? titleRegex,
    string? className,
    string? classRegex,
    string expectedErrorFragment)
  {
    var ok = WindowMatcher.TryCreate(title, titleRegex, className, classRegex, out var matcher, out var error);

    Assert.False(ok);
    Assert.Null(matcher);
    Assert.Contains(expectedErrorFragment, error, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void IsMatch_ExactTitleIsCaseSensitive()
  {
    Assert.True(WindowMatcher.TryCreate("Gemini", null, null, null, out var matcher, out _));
    Assert.NotNull(matcher);

    Assert.True(matcher.IsMatch(nint.Zero, "Gemini"));
    Assert.False(matcher.IsMatch(nint.Zero, "gemini"));
    Assert.False(matcher.IsMatch(nint.Zero, "Gemini App"));
  }

  [Fact]
  public void IsMatch_TitleRegexRespectsCaseAndInlineFlag()
  {
    Assert.True(WindowMatcher.TryCreate(null, "^Gemini$", null, null, out var sensitive, out _));
    Assert.True(WindowMatcher.TryCreate(null, "(?i)^gemini$", null, null, out var insensitive, out _));

    Assert.True(sensitive!.IsMatch(nint.Zero, "Gemini"));
    Assert.False(sensitive.IsMatch(nint.Zero, "gemini"));
    Assert.True(insensitive!.IsMatch(nint.Zero, "gemini"));
    Assert.True(insensitive.IsMatch(nint.Zero, "GEMINI"));
  }

  [Fact]
  public void IsMatch_TitleRegexTimesOutGracefullyOnCatastrophicBacktracking()
  {
    Assert.True(WindowMatcher.TryCreate(null, @"^(a+)+$", null, null, out var matcher, out _));
    Assert.NotNull(matcher);

    var input = new string('a', 40) + "!";
    Assert.False(matcher.IsMatch(nint.Zero, input));
  }

  [Fact]
  public void IsMatch_CombinesClassRegexAndTitleWithAndSemantics()
  {
    var window = new NativeWindow();
    window.CreateHandle(new CreateParams { Caption = "Target" });
    try
    {
      var className = WindowController.GetWindowClass(window.Handle);

      Assert.NotEmpty(className);
      Assert.True(WindowMatcher.TryCreate("Target", null, null, $"^{System.Text.RegularExpressions.Regex.Escape(className)}$", out var matcher, out _));
      Assert.NotNull(matcher);

      Assert.True(matcher.IsMatch(window.Handle, "Target"));
      Assert.False(matcher.IsMatch(window.Handle, "Other"));
      Assert.False(matcher.IsMatch(nint.Zero, "Target"));
    }
    finally
    {
      window.DestroyHandle();
    }
  }

  [Fact]
  public void IsMatch_ExactClassIsCaseSensitiveAndCombinesWithTitle()
  {
    var window = new NativeWindow();
    window.CreateHandle(new CreateParams { Caption = "Target" });
    try
    {
      var className = WindowController.GetWindowClass(window.Handle);

      Assert.NotEmpty(className);
      Assert.True(WindowMatcher.TryCreate("Target", null, className, null, out var matcher, out _));
      Assert.NotNull(matcher);

      Assert.True(matcher.IsMatch(window.Handle, "Target"));
      Assert.False(matcher.IsMatch(window.Handle, "Other"));
      Assert.False(matcher.IsMatch(nint.Zero, "Target"));

      var differentCase = className.ToUpperInvariant() == className
        ? className.ToLowerInvariant()
        : className.ToUpperInvariant();
      if (!string.Equals(differentCase, className, StringComparison.Ordinal))
      {
        Assert.True(WindowMatcher.TryCreate(null, null, differentCase, null, out var wrongCase, out _));
        Assert.False(wrongCase!.IsMatch(window.Handle, "Target"));
      }
    }
    finally
    {
      window.DestroyHandle();
    }
  }
}

// Serializes tests that mutate the static WindowRuleLoader.ReportError seam.
[Collection("RuleLoader")]
public sealed class WindowRuleLoaderTests : IDisposable
{
  private readonly string _tempDir;
  private readonly Action<string, string> _originalReporter;
  private readonly List<string> _errors = [];
  private readonly Dictionary<string, Func<nint?, bool>> _handlers;

  public WindowRuleLoaderTests()
  {
    _tempDir = Path.Combine(Path.GetTempPath(), $"WindowHandlerTests_{Guid.NewGuid():N}");
    Directory.CreateDirectory(_tempDir);

    _originalReporter = WindowRuleLoader.ReportError;
    WindowRuleLoader.ReportError = (_, message) => _errors.Add(message);

    _handlers = new Dictionary<string, Func<nint?, bool>>(StringComparer.Ordinal)
    {
      ["NumpadCtrl5"] = _ => true,
      ["NumpadCtrlDiv"] = _ => true,
      ["NumpadCtrlAdd"] = _ => true,
    };
  }

  public void Dispose()
  {
    WindowRuleLoader.ReportError = _originalReporter;
    if (Directory.Exists(_tempDir))
      Directory.Delete(_tempDir, recursive: true);
  }

  [Fact]
  public void Load_ReturnsEmptyWithoutErrorWhenFileDoesNotExist()
  {
    var path = Path.Combine(_tempDir, "missing.json");

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Empty(_errors);
  }

  [Fact]
  public void Load_SupportsCommentsTrailingCommasAndCaseInsensitiveKeys()
  {
    var path = WriteJson(
      """
      [
        // Comment allowed
        {
          "TITLE": "Notepad",
          "Actions": [
            "NumpadCtrl5",
          ],
        },
      ]
      """);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Single(rules);
    Assert.Empty(_errors);
    Assert.True(rules[0].Matcher.IsMatch(nint.Zero, "Notepad"));
    Assert.Single(rules[0].Actions);
  }

  [Fact]
  public void Load_EmptyRulesArrayReturnsEmptyWithoutError()
  {
    var path = WriteJson("""[]""");

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Empty(_errors);
  }

  [Theory]
  [InlineData("")]
  [InlineData("{ invalid json")]
  [InlineData("""{}""")]
  [InlineData("""[ { "title": "A", "unknown": 1, "actions": ["NumpadCtrl5"] } ]""")]
  [InlineData("""[ { "title": "A", "title": "B", "actions": ["NumpadCtrl5"] } ]""")]
  public void Load_ReportsErrorOnMalformedObjectUnknownOrDuplicateJsonProperties(string json)
  {
    var path = WriteJson(json);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Single(_errors);
    Assert.Contains("Failed to read", _errors[0], StringComparison.Ordinal);
  }

  [Fact]
  public void Load_SupportsUtf8BomWithSourceGeneratedContext()
  {
    var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.json");
    File.WriteAllText(
      path,
      """[ { "title": "BomWindow", "actions": ["NumpadCtrl5"] } ]""",
      new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Single(rules);
    Assert.Empty(_errors);
    Assert.True(rules[0].Matcher.IsMatch(nint.Zero, "BomWindow"));
  }

  [Fact]
  public void Load_ReportsErrorWhenRootIsNull()
  {
    var path = WriteJson("""null""");

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Single(_errors);
    Assert.Contains("Expected a JSON array", _errors[0], StringComparison.Ordinal);
  }

  [Fact]
  public void Load_SkipsNullAndInvalidRulesWhileKeepingValidOnes()
  {
    var path = WriteJson(
      """
      [
        null,
        { "title": "NoActions", "actions": [] },
        { "actions": ["NumpadCtrl5"] },
        { "title": "Valid", "actions": ["NumpadCtrl5"] }
      ]
      """);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Single(rules);
    Assert.True(rules[0].Matcher.IsMatch(nint.Zero, "Valid"));
    Assert.Equal(3, _errors.Count);
  }

  [Fact]
  public void Load_RejectsRuleAtomicallyWhenMixingValidAndInvalidActions()
  {
    var path = WriteJson(
      """
      [
        {
          "title": "Mixed",
          "actions": [
            "NumpadCtrl5",
            "NumpadCtrlTypo",
            "   "
          ]
        }
      ]
      """);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Equal(2, _errors.Count);
    Assert.Contains("NumpadCtrlTypo", _errors[0], StringComparison.Ordinal);
    Assert.Contains("invalid action", _errors[1], StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void Load_ReportsIoErrorWhenFileIsLocked()
  {
    var path = WriteJson("""[]""");
    using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Single(_errors);
    Assert.Contains("Failed to read", _errors[0], StringComparison.Ordinal);
  }

  [Fact]
  public void Load_ActionNamesAreCaseSensitive()
  {
    var path = WriteJson(
      """
      [
        { "title": "CaseTest", "actions": ["numpadctrl5"] }
      ]
      """);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Single(_errors);
    Assert.Contains("numpadctrl5", _errors[0], StringComparison.Ordinal);
  }

  [Fact]
  public void Load_PreservesMultipleActionExecutionOrder()
  {
    List<string> executed = [];
    Dictionary<string, Func<nint?, bool>> orderedHandlers = new(StringComparer.Ordinal)
    {
      ["First"] = _ => { executed.Add("First"); return true; },
      ["Second"] = _ => { executed.Add("Second"); return true; },
      ["Third"] = _ => { executed.Add("Third"); return true; },
    };

    var path = WriteJson(
      """
      [
        { "title": "Multi", "actions": ["Third", "First", "Second"] }
      ]
      """);

    var rules = WindowRuleLoader.Load(path, "TestApp", orderedHandlers);

    Assert.Single(rules);
    Assert.Empty(_errors);
    foreach (var action in rules[0].Actions) action(nint.Zero);
    Assert.Equal(["Third", "First", "Second"], executed);
  }

  [Fact]
  public void Load_ReportsErrorWhenActionsPropertyMissing()
  {
    var path = WriteJson("""[ { "title": "MissingActions" } ]""");

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Single(_errors);
    Assert.Contains("no actions", _errors[0], StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void Load_ReportsExplicitErrorWhenActionEntryIsNull()
  {
    var path = WriteJson("""[ { "title": "NullAction", "actions": [ null ] } ]""");

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Empty(rules);
    Assert.Single(_errors);
    Assert.Contains("cannot be null", _errors[0], StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public void Load_AllowsWhitespaceOnlyExactTitle()
  {
    var path = WriteJson(
      """
      [
        { "title": "   ", "actions": ["NumpadCtrl5"] }
      ]
      """);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Single(rules);
    Assert.Empty(_errors);
    Assert.True(rules[0].Matcher.IsMatch(nint.Zero, "   "));
    Assert.False(rules[0].Matcher.IsMatch(nint.Zero, " "));
  }

  [Fact]
  public void Load_SupportsExactClassSelector()
  {
    var window = new NativeWindow();
    window.CreateHandle(new CreateParams());
    try
    {
      var className = WindowController.GetWindowClass(window.Handle);
      var path = WriteJson(
        $$"""
        [
          { "class": "{{className}}", "actions": ["NumpadCtrl5"] }
        ]
        """);

      var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

      Assert.Single(rules);
      Assert.Empty(_errors);
      Assert.True(rules[0].Matcher.IsMatch(window.Handle, "AnyTitle"));
      Assert.False(rules[0].Matcher.IsMatch(nint.Zero, "AnyTitle"));
    }
    finally
    {
      window.DestroyHandle();
    }
  }

  [Fact]
  public void Load_DefaultProjectConfigurationIsValid()
  {
    var configPath = Path.Combine(AppContext.BaseDirectory, "WindowHandler.json");
    Assert.True(File.Exists(configPath), $"Expected '{configPath}' in test output directory.");

    var rules = WindowRuleLoader.Load(configPath, "WindowHandler", _handlers);

    Assert.Equal(2, rules.Count);
    Assert.Empty(_errors);
    Assert.All(rules, r => Assert.Single(r.Actions));
    Assert.False(rules[1].Matcher.IsMatch(nint.Zero, "gemini"));
    Assert.False(rules[1].Matcher.IsMatch(nint.Zero, "Gemini 2"));
  }

  [Fact]
  public void IsMatch_PermissiveClassRegexDoesNotMatchInvalidWindowHandle()
  {
    Assert.True(WindowMatcher.TryCreate(null, null, null, ".*", out var matcher, out _));
    Assert.NotNull(matcher);
    Assert.False(matcher.IsMatch(nint.Zero, "AnyTitle"));
  }

  [Fact]
  public void Load_SkipsRuleWithInvalidRegexWhileKeepingValidRules()
  {
    var path = WriteJson(
      """
      [
        { "titleRegex": "[unclosed", "actions": ["NumpadCtrl5"] },
        { "title": "GoodRule", "actions": ["NumpadCtrl5"] }
      ]
      """);

    var rules = WindowRuleLoader.Load(path, "TestApp", _handlers);

    Assert.Single(rules);
    Assert.True(rules[0].Matcher.IsMatch(nint.Zero, "GoodRule"));
    Assert.Single(_errors);
    Assert.Contains("titleRegex", _errors[0], StringComparison.Ordinal);
  }

  [Fact]
  public void IsMatch_CombinesTitleRegexAndClassRegexWithAndSemantics()
  {
    var window = new NativeWindow();
    window.CreateHandle(new CreateParams());
    try
    {
      var className = WindowController.GetWindowClass(window.Handle);
      var classPattern = $"^{System.Text.RegularExpressions.Regex.Escape(className)}$";
      Assert.True(WindowMatcher.TryCreate(null, "^Foo\\d+$", null, classPattern, out var matcher, out _));
      Assert.NotNull(matcher);

      Assert.True(matcher.IsMatch(window.Handle, "Foo42"));
      Assert.False(matcher.IsMatch(window.Handle, "Bar42"));
      Assert.False(matcher.IsMatch(nint.Zero, "Foo42"));
    }
    finally
    {
      window.DestroyHandle();
    }
  }

  private string WriteJson(string content)
  {
    var path = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.json");
    File.WriteAllText(path, content);
    return path;
  }
}
