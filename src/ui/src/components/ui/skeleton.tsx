import * as React from "react"

import { cn } from "@/lib/utils"

// A placeholder block for content that is still loading. Purely visual: the caller hides it from assistive
// technology (aria-hidden on the wrapper) and announces the loading state itself. The pulse stops under
// prefers-reduced-motion; the block stays.
function Skeleton({ className, ...props }: React.ComponentProps<"div">) {
  return (
    <div
      data-slot="skeleton"
      className={cn(
        "animate-pulse rounded-md bg-muted motion-reduce:animate-none",
        className
      )}
      {...props}
    />
  )
}

export { Skeleton }
