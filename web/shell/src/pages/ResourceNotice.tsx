import type { Resource } from '../api/useResource.ts'

export const TOO_MANY_REQUESTS_MESSAGE = 'Too many requests. Try again in a minute.'
export const PERIOD_FORMAT_MESSAGE = 'Period must be in YYYY-MM format.'

interface ResourceNoticeProps {
  readonly resource: Resource<unknown>
  /** What the page shows, for the messages: "customers", "the billing statement". */
  readonly what: string
  /** The text of a 400 when the server sent none. */
  readonly invalidFallback?: string
}

/**
 * The text for every state of a resource but a loaded one. A denied resource (module not in plan) shows nothing:
 * the module page shows the upgrade prompt. An expired session shows nothing either, the session layer owns it.
 */
export function ResourceNotice({ resource, what, invalidFallback }: ResourceNoticeProps) {
  switch (resource.status) {
    case 'loading':
      return resource.data === undefined ? <p>Loading…</p> : null
    case 'forbidden':
      return <p role="alert">Only a tenant admin can see {what}.</p>
    case 'tooMany':
      return (
        <div>
          <p role="alert">{TOO_MANY_REQUESTS_MESSAGE}</p>
          <button type="button" onClick={resource.reload}>
            Try again
          </button>
        </div>
      )
    case 'invalid':
      return <p role="alert">{resource.message ?? invalidFallback ?? `Could not load ${what}.`}</p>
    case 'notFound':
    case 'error':
      return (
        <div>
          <p role="alert">Could not load {what}.</p>
          <button type="button" onClick={resource.reload}>
            Try again
          </button>
        </div>
      )
    default:
      return null
  }
}
