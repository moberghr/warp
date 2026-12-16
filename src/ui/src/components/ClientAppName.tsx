/**
 * The name of a frontend application, as every page shows it. The one place to change when a frontend can be stored
 * without a name of its own: the stored value stays the key in links and queries, only what is shown differs.
 */
export function ClientAppName({ application }: { application: string }) {
  return <>{application}</>;
}
