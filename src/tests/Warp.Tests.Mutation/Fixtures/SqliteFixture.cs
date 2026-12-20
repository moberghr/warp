using Warp.Tests.Fixtures;

namespace Warp.Tests.Mutation.Fixtures;

/// <summary>
/// Warp.Tests' own SQLite fixture (<see cref="SqliteClassFixture"/>), shared by the whole collection: a temporary
/// database file, a connection per context behind Warp's write gate, and Respawn between tests. Being that type is what
/// makes the bases' <c>SqliteSkip.When</c> skips apply here too, and a connection per context is what lets several
/// workers of one test run at once, as they do in production.
/// </summary>
public sealed class SqliteFixture : SqliteClassFixture;

[CollectionDefinition]
public class SqliteCollection : ICollectionFixture<SqliteFixture>;
