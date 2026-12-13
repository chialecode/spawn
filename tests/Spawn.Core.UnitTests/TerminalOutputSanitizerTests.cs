using Xunit;

namespace Spawn.Core.UnitTests;

public sealed class TerminalOutputSanitizerTests
{
    [Fact]
    public void Sanitize_EscapesAllC0DelAndC1ControlCharacters_WhilePreservingUtf8AndCjk()
    {
        string payload = "Game\x07\x1b[31mRed\x1b]0;Spoof\x07\x7f\u0080\u009b2J\x00中文测试";
        string sanitized = TerminalOutputSanitizer.Sanitize(payload);

        Assert.DoesNotContain('\x00', sanitized);
        Assert.DoesNotContain('\x07', sanitized);
        Assert.DoesNotContain('\x1b', sanitized);
        Assert.DoesNotContain('\x7f', sanitized);
        Assert.DoesNotContain('\u0080', sanitized);
        Assert.DoesNotContain('\u009b', sanitized);
        Assert.Contains("\\u0007", sanitized, StringComparison.Ordinal);
        Assert.Contains("\\u001b", sanitized, StringComparison.Ordinal);
        Assert.Contains("\\u007f", sanitized, StringComparison.Ordinal);
        Assert.Contains("\\u0080", sanitized, StringComparison.Ordinal);
        Assert.Contains("\\u009b", sanitized, StringComparison.Ordinal);
        Assert.Contains("\\u0000", sanitized, StringComparison.Ordinal);
        Assert.Contains("中文测试", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizeJsonPayload_PreservesFormattingWhitespace_AndSanitizeDiagnosticLineEscapesNewlines()
    {
        string json = "{\n\t\"msg\": \"hi\x1b[2J\u009bK\"\r\n}";
        string cleanedJson = TerminalOutputSanitizer.SanitizeJsonPayload(json);
        Assert.Contains("\n\t", cleanedJson, StringComparison.Ordinal);
        Assert.Contains("\r\n", cleanedJson, StringComparison.Ordinal);
        Assert.DoesNotContain('\x1b', cleanedJson);
        Assert.DoesNotContain('\u009b', cleanedJson);
        Assert.Contains("\\u001b", cleanedJson, StringComparison.Ordinal);
        Assert.Contains("\\u009b", cleanedJson, StringComparison.Ordinal);

        string singleLine = TerminalOutputSanitizer.SanitizeDiagnosticLine("line1\nline2\r\t\x07");
        Assert.DoesNotContain('\n', singleLine);
        Assert.DoesNotContain('\r', singleLine);
        Assert.DoesNotContain('\t', singleLine);
        Assert.DoesNotContain('\x07', singleLine);
        Assert.Contains("\\u000a", singleLine, StringComparison.Ordinal);
        Assert.Contains("\\u000d", singleLine, StringComparison.Ordinal);
        Assert.Contains("\\u0009", singleLine, StringComparison.Ordinal);
        Assert.Contains("\\u0007", singleLine, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_CleanTextReturnsOriginalReference_AndNullReturnsEmpty()
    {
        string clean = "SPAWN v0.1.1 正常诊断消息 123";
        Assert.Same(clean, TerminalOutputSanitizer.Sanitize(clean));
        Assert.Equal(string.Empty, TerminalOutputSanitizer.Sanitize(null));
        Assert.Equal(string.Empty, TerminalOutputSanitizer.Sanitize(string.Empty));
    }
}
