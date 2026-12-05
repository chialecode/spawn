namespace Spawn.Host.Helpers;

/// <summary>
/// The only font sizes the desktop shell may use (see docs/design-rules/DESIGN.md §1.3).
/// XAML references the matching <c>FontSize*</c> resources in Themes/Controls.xaml;
/// code-behind uses these constants. Chinese sentences never go below <see cref="Caption"/>;
/// <see cref="Meta"/> is reserved for monospace numbers, timestamps and short badge labels.
/// </summary>
public static class TypeScale
{
    /// <summary>Game title in the detail header and large statistic numbers.</summary>
    public const double Display = 22;

    /// <summary>Page, sidebar and dialog titles.</summary>
    public const double Title = 18;

    /// <summary>Section headings inside a page.</summary>
    public const double Section = 16;

    /// <summary>Body text, list rows, buttons, tabs and inputs.</summary>
    public const double Body = 14;

    /// <summary>One-line descriptions and secondary information. Minimum size for Chinese text.</summary>
    public const double Caption = 13;

    /// <summary>Monospace numbers, timestamps and short badge labels only; never for sentences.</summary>
    public const double Meta = 12;

    /// <summary>All allowed sizes, largest first.</summary>
    public static IReadOnlyList<double> All { get; } = [Display, Title, Section, Body, Caption, Meta];
}
