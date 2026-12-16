using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Warp.Tests.Helpers;

// EF builds one internal service provider per distinct options shape (provider, extension order, ReplaceService,
// ConfigureWarnings, interceptors...) and caches it for the whole process. Once the cache holds twenty, EF raises
// ManyServiceProvidersCreatedWarning (an error by default) on EVERY provider it builds after that, a cached shape or
// not: EnableServiceProviderCaching(false) alone keeps a shape out of the count but does not keep its test from
// throwing. A NoDb run whose cached shapes reached twenty failed whichever uncached test the scheduler happened to
// run last (StorageTypeConventionTests' converter copies), so the flake moved with test order.
//
// A test whose options shape is its own (a hostile convention context, a converter copy, a warnings set no product
// host uses) builds it through Uncached(): its provider is never cached, and the cap warning, which is about the
// cache, is ignored for it. Shapes a real host builds (AddWarp's TContext and Warp's own context, per provider) stay
// cached, as they are in an application. EfServiceProviderBudget fails a NoDb run whose cached shapes go past its
// budget, well before EF's twenty.
internal static class EfServiceProviderCaching
{
    public static TBuilder Uncached<TBuilder>(this TBuilder builder)
        where TBuilder : DbContextOptionsBuilder
    {
        builder
            .EnableServiceProviderCaching(false)
            .ConfigureWarnings(x => x.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));

        return builder;
    }
}
