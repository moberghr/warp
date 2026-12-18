using System.Text;
using Shouldly;
using Warp.Tests.TestData.Handlers;
using Warp.Tests.TestData.Sagas;
using Warp.Worker;

namespace Warp.Tests.Worker;

[Trait("Category", "NoDb")]
public class JobTypesTests
{
    [TimedFact]
    public void Resolve_AStoredAssemblyQualifiedName_ReturnsItsType()
    {
        // The name a job row stores; resolved once per process and served from the cache after.
        var name = typeof(UnitRequest).AssemblyQualifiedName!;

        var first = JobTypes.Resolve(name);
        var second = JobTypes.Resolve(name);

        first.ShouldBe(typeof(UnitRequest));
        second.ShouldBeSameAs(first);
    }

    [TimedFact]
    public void ResolveAndResolveHandler_ACachedName_AllocateNothing()
    {
        // The type check runs once, with the first resolution; every later job of the type is a cache read.
        var jobName = typeof(UnitRequest).AssemblyQualifiedName!;
        var handlerName = typeof(UnitCommand).AssemblyQualifiedName!;
        JobTypes.Resolve(jobName).ShouldNotBeNull();
        JobTypes.ResolveHandler(handlerName).ShouldNotBeNull();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var job = JobTypes.Resolve(jobName);
        var handler = JobTypes.ResolveHandler(handlerName);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        job.ShouldBe(typeof(UnitRequest));
        handler.ShouldBe(typeof(UnitCommand));
        allocated.ShouldBe(0);
    }

    [TimedFact]
    public void Resolve_AMessageTypeName_ReturnsItsType()
    {
        // A routed child stores its message's type.
        JobTypes.Resolve(typeof(BarrierStartMessage).AssemblyQualifiedName!).ShouldBe(typeof(BarrierStartMessage));
    }

    [TimedFact]
    public void Resolve_ANameThatDoesNotResolve_ReturnsNull()
    {
        // The caller fails the job with "Unknown type"; nothing is cached for it.
        JobTypes.Resolve("Warp.Tests.NoSuchType, Warp.Tests").ShouldBeNull();
    }

    [TimedFact]
    public void Resolve_ATypeThatIsNotAJobOrAMessage_ReturnsNull()
    {
        JobTypes.Resolve(typeof(JobTypeCheckProbe).AssemblyQualifiedName!).ShouldBeNull();
    }

    [TimedTheory]
    [InlineData(typeof(StringBuilder))]
    [InlineData(typeof(Uri))]
    [InlineData(typeof(List<string>))]
    public void Resolve_AFrameworkTypesAssemblyQualifiedName_ReturnsNull(Type type)
    {
        JobTypes.Resolve(type.AssemblyQualifiedName!).ShouldBeNull();
    }

    [TimedFact]
    public void Resolve_AHandlerTypeName_ReturnsNull()
    {
        // A job's type is the request, never its handler.
        JobTypes.Resolve(typeof(UnitCommand).AssemblyQualifiedName!).ShouldBeNull();
    }

    [TimedFact]
    public void ResolveHandler_AHandlerTypeName_ReturnsItsTypeFromTheCacheAfter()
    {
        var name = typeof(UnitCommand).AssemblyQualifiedName!;

        var first = JobTypes.ResolveHandler(name);
        var second = JobTypes.ResolveHandler(name);

        first.ShouldBe(typeof(UnitCommand));
        second.ShouldBeSameAs(first);
    }

    [TimedTheory]
    [InlineData(typeof(UnitRequest))]
    [InlineData(typeof(JobTypeCheckProbe))]
    [InlineData(typeof(StringBuilder))]
    public void ResolveHandler_ATypeThatIsNotAHandler_ReturnsNull(Type type)
    {
        JobTypes.ResolveHandler(type.AssemblyQualifiedName!).ShouldBeNull();
    }

    [TimedFact]
    public void ResolveHandler_ANameThatDoesNotResolve_ReturnsNull()
    {
        JobTypes.ResolveHandler("Warp.Tests.NoSuchHandler, Warp.Tests").ShouldBeNull();
    }
}
