# API reference

Base URL: the Lambda function URL in production, `http://localhost:5080` locally.
The full interactive contract is in Swagger at `http://localhost:5080/swagger` when the API runs locally. Swagger is not exposed in production.

## Conventions

- **Auth:** `Authorization: Bearer <accessToken>`. Access tokens last 15 minutes. Use `POST /auth/refresh` for a new pair; refresh tokens rotate on every use.
- **JSON:** camelCase, and enums as strings (`"Loan"`, `"RequestInfo"`).
- **Errors:** [ProblemDetails](https://www.rfc-editor.org/rfc/rfc9457) with `status`, `title` and a safe `detail`. No stack traces.

| Status | Meaning |
|---|---|
| 400 | Invalid input, an illegal status change, or a missing reason |
| 401 | Not signed in, wrong credentials, or expired session |
| 403 | Wrong role, or an officer acting on an application they haven't claimed |
| 404 | Not found, **including another customer's data** (so it isn't revealed) |
| 409 | Conflict, such as claiming an already-claimed application or approving a loan before its salary slip is verified |
| 429 | Too many failed sign-ins (5 in 15 minutes) or assistant messages (30 per hour) |

`GET /health` is public and returns `{"status":"ok"}`.

## Auth (public)

| Method | Path | Body | Notes |
|---|---|---|---|
| POST | `/auth/register` | `email`, `password` (8–128), `phone` (10–15 digits) | Emails a 6-digit code |
| POST | `/auth/verify-otp` | `email`, `code` | Code expires in 10 minutes, 5 attempts |
| POST | `/auth/resend-otp` | `email` | At most once a minute |
| POST | `/auth/login` | `email`, `password` | Returns `accessToken`, `refreshToken`, `userId`, `email`, `role` |
| POST | `/auth/refresh` | `refreshToken` | Rotates the token. Reusing an old one ends all sessions. |

## Customer

All of these only ever return the signed-in customer's own data.

| Method | Path | Body | Notes |
|---|---|---|---|
| GET | `/me/profile` | | PAN and Aadhaar are masked |
| PUT | `/me/profile` | `name`, `dob`, `address`, `occupation`, `monthlyIncome`, `pan?`, `aadhaar?` | PAN and Aadhaar are encrypted at rest |
| GET | `/products` | | Any signed-in role. Two seeded products: `SAVINGS`, `LOAN` |
| POST | `/applications` | `productCode`, `savings?` or `loan?` | Creates a draft |
| PUT | `/applications/{id}` | `savings?` or `loan?` | Only while `Draft` or `ActionRequired` |
| POST | `/applications/{id}/submit` | | A loan needs a salary slip first. Moves to `KycPending` or `UnderReview`. |
| GET | `/applications` | | List |
| GET | `/applications/{id}` | | Detail with history, documents and the rejection reason |
| POST | `/loans/emi-preview` | `amount` (10,000–5,000,000), `tenureMonths` (6–360) | Same formula as submission. Warns when EMI is over 50% of income. |
| POST | `/kyc/upload-url` | `type`, `contentType`, `sizeBytes`, `applicationId?` | `applicationId` only for `SalarySlip`. PDF/JPG/PNG, at most 5 MB. Returns a presigned PUT valid for 5 minutes. |
| POST | `/kyc/documents` | `type`, `s3Key`, `applicationId?` | Checks the uploaded file again, then saves it as `Uploaded` |
| GET | `/kyc/documents` | | Status and any rejection reason |
| GET | `/notifications` | | Any signed-in role |
| PATCH | `/notifications/{id}/read` | | Any signed-in role |
| POST | `/tickets` | `subject`, `body`, `applicationId?` | |
| GET | `/tickets` | | |
| GET | `/tickets/{id}` | | |
| POST | `/tickets/{id}/messages` | `body` | Reopens the ticket. 409 if closed. |
| GET | `/assistant/start` | | Greeting, rule-based tips and three starter questions. No AI call. |
| POST | `/assistant/chat` | `messages`: up to 12 `{ role: "customer" \| "assistant", text }`, alternating, starting and ending with the customer | Returns `reply`, `suggestedQuestions`, `suggestTicket`, `applicationId`, `available`. 30 per hour. |

## Officer

| Method | Path | Body | Notes |
|---|---|---|---|
| GET | `/officer/queue` | | `KycPending` and `UnderReview` applications that are unclaimed or claimed by you |
| POST | `/officer/applications/{id}/claim` | | Atomic. 409 if someone else has it. |
| GET | `/officer/applications/{id}` | | Detail with profile (PAN/Aadhaar masked). The view is audited. |
| GET | `/officer/applications/{id}/history` | | Status history |
| POST | `/officer/kyc/{docId}/verify` | | Needs your claim on one of the customer's waiting applications. Verifying the last KYC document moves all `KycPending` applications to `UnderReview`. |
| POST | `/officer/kyc/{docId}/reject` | `reason` | Reason required. The customer is notified and emailed. |
| GET | `/officer/kyc/{docId}/view-url` | | Presigned GET, valid for 5 minutes. The view is audited. |
| POST | `/officer/applications/{id}/decision` | `decision` (`Approve`, `Reject`, `RequestInfo`), `reason?`, `rejectionCategory?` | Reason required for `Reject` and `RequestInfo`. A loan can't be approved until its salary slip is verified. |

## Support agent

| Method | Path | Body | Notes |
|---|---|---|---|
| GET | `/agent/tickets` | | Ticket queue |
| GET | `/agent/tickets/{id}` | | Thread, the customer's application and KYC status, and the latest AI suggestion |
| POST | `/agent/tickets/{id}/analyze` | | AI summary, sentiment, category, next-best actions and draft reply. Saved and audited. |
| POST | `/agent/tickets/{id}/reply` | `body`, `suggestionId?` | Sends the reply. With `suggestionId`, the text is saved as that suggestion's `FinalReply`. |
| POST | `/agent/tickets/{id}/close` | | |

## Admin

| Method | Path | Body | Notes |
|---|---|---|---|
| GET | `/admin/audit?page=1&pageSize=50` | | Audit log, newest first. Page size up to 200. |
| POST | `/admin/staff` | `email`, `password`, `role` | Creates an Officer, SupportAgent or Admin account |
