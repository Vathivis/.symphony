# Linear tracker adapter profile

## Selection and provider fields

The exact `tracker.kind` value is `linear`.

| `tracker.provider` key | Default | Meaning and validation |
| --- | --- | --- |
| `endpoint` | `https://api.linear.app/graphql` | Absolute HTTP or HTTPS URI |
| `project_slug` | none | Required, non-blank Linear project slug |
| `api_key` | host `LINEAR_API_KEY` | Literal string or exact `$VAR_NAME`; empty is missing |
| `assignee` | null | Optional Linear assignee ID required for dispatch |
| `page_size` | `50` | Integer from 1 through 250 |
| `timeout_ms` | `30000` | Positive request timeout in milliseconds |

Unknown provider keys are preserved in the effective provider map and ignored
by this adapter. Validation errors use `invalid_tracker_config` or
`missing_tracker_secret` and never include the secret value.

The adapter always declares `LINEAR_API_KEY` as a child-process secret. If
`api_key` is an exact reference such as `$MY_LINEAR_KEY`, it also declares that
name. The launcher removes every declared name from the coding-agent child.

## Scope, reads, and limits

Candidate reads filter by the configured project `slugId` and the requested
provider-native state names. ID refreshes filter by the same project and by the
opaque requested Linear issue IDs. Empty state or ID input returns an empty
list without an HTTP request.

Both reads use Linear cursor pagination and preserve page order. `page_size`
sets the top-level connection size. A repeated or missing continuation cursor
and more than 10,000 pages fail atomically with `tracker_pagination`.

The response limit is 10 MiB per HTTP response. Labels and inverse issue
relations request up to 250 entries per issue. Blocker metadata is best effort.
An inverse-relation connection with another page is incomplete and therefore
cannot pass the adapter's dispatchability check. A missing or malformed
inverse-relation connection also normalizes to an empty `blocked_by` list but
remains non-dispatchable.

## Identity and normalization

- `id` is the opaque Linear issue UUID used for refresh and scheduler maps.
- `native_ref.linear_issue_id` preserves that provider UUID.
- `native_ref.project_slug` preserves the selected project scope.
- `identifier`, `title`, and provider state spelling are preserved.
- Missing description, branch, URL, assignee, priority, or timestamps become
  null.
- Missing labels and blockers become empty lists.
- Labels are trimmed, lowercased, blank values are removed, and duplicates are
  removed.
- Every integer Linear priority is preserved. Non-integer values become null;
  only values 1 through 4 enter the scheduler's priority bucket.
- Valid RFC 3339 timestamps become `DateTimeOffset`; unusable values become
  null.

A state-list record with an invalid required field is logged and omitted. An ID
refresh record with an invalid required field fails the full refresh. Duplicate
IDs or IDs outside the requested set also fail the full refresh. Requested IDs
that Linear omits are returned as missing, as required by the adapter contract.

## Dispatchability

`dispatchable` is explicit. It is true only when both conditions hold:

1. no `assignee` filter is configured, or the issue assignee ID matches it;
2. the inverse-relation connection is complete, and every reported `blocks`
   relation has a usable state in the configured terminal-state set.

The generic scheduler then applies active-state, terminal-state, required-label,
claim, and concurrency checks. It does not inspect the Linear payload.

## Error mapping

| Category | Linear or .NET condition |
| --- | --- |
| `unsupported_tracker_kind` | No registered adapter accepts the selected kind |
| `invalid_tracker_config` | Invalid provider type, URI, scope, limits, or client kind |
| `missing_tracker_secret` | Omitted or empty resolved API key |
| `tracker_request` | `HttpRequestException`, `IOException`, or adapter timeout |
| `tracker_status` | Non-success HTTP status other than a recognized rate limit |
| `tracker_response` | Malformed JSON, GraphQL error, malformed connection or record, duplicate or unexpected ID, or oversized response |
| `tracker_pagination` | Missing/repeated cursor or page safety limit |
| `tracker_rate_limited` | HTTP 429 or GraphQL `RATELIMITED` |

Messages are short and portable. Response bodies and credentials are not put in
the message.

## Agent tools

This adapter does not publish provider-native agent tools. It is a read adapter
for scheduler state and ID refresh. Tracker mutations remain outside the host
adapter in this version.
