/**
 * The name of a frontend application, as every page shows it. A frontend whose page sends no name is stored as `~` and its
 * host, with `~` for each `:` (`~shop.test~8443`), which no name can look like (§8.27). It is shown as the host, marked, so
 * it never reads as a chosen name. The stored value stays the key in links and queries.
 */
export function ClientAppName({ application }: { application: string }) {
  if (!application.startsWith('~')) {
    return <>{application}</>;
  }

  return (
    <>
      {application.slice(1).replace(/~/g, ':')}{' '}
      <span
        className="rounded-full border border-border px-2 py-0.5 align-middle text-xs font-normal text-muted-foreground"
        title="The page sends no name. Add data-app to its script tag to name it."
      >
        Unnamed
      </span>
    </>
  );
}
