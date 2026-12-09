using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Warp.Core;
using Warp.Core.Data.Queries;
using Warp.Core.Entities;

namespace Warp.Tests.Helpers;

/// <summary>
/// Rule 2.14: <c>Job.RunId</c> is a concurrency token on Warp's own context, which the dashboard's services use too,
/// so every tracked job they save carries the run-id predicate. That is safe only because each such save writes a
/// row its own transaction row-locked before reading it: the run id cannot move in between, and the predicate
/// changes neither the rows the update locks nor their order. This guard checks exactly that on a host's
/// <c>IWarpContext</c>: every modified or deleted <see cref="Job"/> entry a save writes must be the very instance
/// <c>IWarpSqlQueries.LockJobByIdWaitAsync</c> returned on that context, inside the transaction that saves it.
/// Anything else is recorded in <see cref="Violations"/>.
/// </summary>
internal sealed class JobSaveLockGuard
{
    private readonly ConditionalWeakTable<DbContext, LockedRows> _locked = [];
    private readonly ConditionalWeakTable<DbContext, object> _watched = [];
    private readonly ConcurrentQueue<string> _violations = new();
    private int _guardedSaves;

    public IReadOnlyCollection<string> Violations => [.. _violations];

    // Tracked job updates the guard checked: a test asserts it saw the saves it is about.
    public int GuardedSaves => Volatile.Read(ref _guardedSaves);

    public void Install(IServiceCollection services)
    {
        var queries = services.Last(x => x.ServiceType == typeof(IWarpSqlQueries<TestContext>));
        services.Remove(queries);
        services.Add(new ServiceDescriptor(
            typeof(IWarpSqlQueries<TestContext>),
            x => LockRecordingProxy.Wrap((IWarpSqlQueries<TestContext>)Resolve(queries, x), this),
            queries.Lifetime));

        var warpContext = services.Last(x => x.ServiceType == typeof(IWarpContext));
        services.Remove(warpContext);
        services.Add(new ServiceDescriptor(
            typeof(IWarpContext),
            x =>
            {
                var handle = (IWarpContext)Resolve(warpContext, x);
                Watch(handle.Context);

                return handle;
            },
            warpContext.Lifetime));
    }

    private static object Resolve(ServiceDescriptor descriptor, IServiceProvider services) =>
        descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(services)
            ?? ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);

    // Once per context instance: the context is pooled, so a later lease is the same instance.
    private void Watch(DbContext context) =>
        _watched.GetValue(context, x =>
        {
            x.SavingChanges += (sender, _) => Check((DbContext)sender!);

            return new object();
        });

    private void Check(DbContext context)
    {
        var transaction = context.Database.CurrentTransaction;
        var rows = _locked.GetValue(context, _ => new LockedRows());

        // Entries() detects changes first, so a property set on a tracked job shows as Modified here.
        foreach (var entry in context.ChangeTracker.Entries<Job>())
        {
            if (entry.State is not (EntityState.Modified or EntityState.Deleted))
            {
                continue;
            }

            Interlocked.Increment(ref _guardedSaves);
            if (transaction is null || !rows.Holds(entry.Entity, transaction))
            {
                _violations.Enqueue(
                    $"Job {entry.Entity.Id} saved ({entry.State}) on the Warp context without a row lock taken by the saving transaction before it was read.");
            }
        }
    }

    private void Record(DbContext context, IDbContextTransaction? transaction, Job? job)
    {
        if (job is not null && transaction is not null)
        {
            _locked.GetValue(context, _ => new LockedRows()).Add(job, transaction);
        }
    }

    private sealed class LockedRows
    {
        private readonly Lock _gate = new();
        private readonly List<(object Entity, IDbContextTransaction Transaction)> _rows = [];

        public void Add(object entity, IDbContextTransaction transaction)
        {
            lock (_gate)
            {
                _rows.Add((entity, transaction));
            }
        }

        public bool Holds(object entity, IDbContextTransaction transaction)
        {
            lock (_gate)
            {
                return _rows.Any(x => ReferenceEquals(x.Entity, entity) && ReferenceEquals(x.Transaction, transaction));
            }
        }
    }

    // Forwards every query to the provider's, recording the job each row lock returns. Not sealed:
    // DispatchProxy.Create derives from it.
    internal class LockRecordingProxy : DispatchProxy
    {
        private IWarpSqlQueries<TestContext> _target = null!;
        private JobSaveLockGuard _guard = null!;

        public static IWarpSqlQueries<TestContext> Wrap(IWarpSqlQueries<TestContext> target, JobSaveLockGuard guard)
        {
            var proxy = Create<IWarpSqlQueries<TestContext>, LockRecordingProxy>();
            var self = (LockRecordingProxy)(object)proxy;
            self._target = target;
            self._guard = guard;

            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (!string.Equals(targetMethod.Name, nameof(IWarpSqlQueries<TestContext>.LockJobByIdWaitAsync), StringComparison.Ordinal))
            {
                return Forward(targetMethod, args);
            }

            // The lock belongs to the transaction open when it is taken (it is held until that one ends).
            var context = (DbContext)args![0]!;
            var transaction = context.Database.CurrentTransaction;

            return RecordAsync((Task<Job?>)Forward(targetMethod, args)!, context, transaction);
        }

        private async Task<Job?> RecordAsync(Task<Job?> locking, DbContext context, IDbContextTransaction? transaction)
        {
            var job = await locking;
            _guard.Record(context, transaction, job);

            return job;
        }

        private object? Forward(MethodInfo targetMethod, object?[]? args)
        {
            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
