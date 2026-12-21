using Warp.Core.Enums;

namespace Warp.Core.Services;

/// <summary>
/// An <see cref="ServerGaugeKeys.UnhandledType"/> key read back. <paramref name="NameCut"/>: the name was too long for
/// the key and was cut, so it is not the stored type name and finds no job.
/// </summary>
internal readonly record struct UnhandledTypeKey(Guid ServerId, JobKind Kind, UnhandledTypeProblem Problem, string Name, bool NameCut);
