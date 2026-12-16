namespace Warp.Core.ClientObservability;

internal enum ClientUrlRuleSegmentKind
{
    Literal = 1,
    Parameter = 2,
    CatchAll = 3,
}

/// <summary>One segment of a <see cref="ClientUrlRule"/>.</summary>
/// <param name="Kind">What the segment matches.</param>
/// <param name="Text">As written in the pattern; a matching segment is stored as this.</param>
/// <param name="Literal">The decoded text to compare with; empty for a parameter.</param>
internal sealed record ClientUrlRuleSegment(ClientUrlRuleSegmentKind Kind, string Text, string Literal);
