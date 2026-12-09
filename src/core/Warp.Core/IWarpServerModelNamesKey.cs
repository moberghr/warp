namespace Warp.Core;

// A value that is equal for two name sources resolving the same names, so the Warp contexts of two hosts with the
// same names share one cached model (WarpModelCacheKeyFactory). Internal: a host's own IWarpServerModelNames is
// keyed by instance instead.
internal interface IWarpServerModelNamesKey
{
    object NamesKey { get; }
}
