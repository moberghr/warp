namespace Warp.Core.ClientObservability;

/// <summary>What a URL holds where a pattern has a parameter.</summary>
/// <param name="Text">The value as the URL spells it.</param>
/// <param name="Label">The parameter, as the pattern writes it.</param>
/// <param name="IsRest">Covered by a catch-all.</param>
internal sealed record ClientUrlValue(string Text, string Label, bool IsRest);
