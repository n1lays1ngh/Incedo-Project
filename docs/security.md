# Security note

What protects customer data in Bank Portal, and what is left for a production version.
All data in the demo is synthetic.

## Sign-in and sessions

| Control | Implementation |
|---|---|
| Passwords | PBKDF2-SHA512, 210,000 iterations, random salt per password. A dummy hash is checked for unknown emails, so response time doesn't reveal whether an account exists. |
| Email verification | A one-time code is emailed at sign-up through SES. It is stored hashed, expires after 10 minutes, allows 5 attempts, and can be resent after 60 seconds. |
| Access token | JWT signed with HMAC-SHA256, 15-minute lifetime. Issuer, audience, signature and lifetime are all validated. The key must be at least 32 bytes or the API refuses to start. |
| Refresh token | 7-day lifetime, stored as an HMAC-SHA256 hash, and rotated on every use. The old token is revoked and points to its replacement. If an already-used token comes back, it may have been stolen, so every session for that user is ended. |
| Login rate limit | 5 failed attempts for the same email and IP within 15 minutes returns 429. Attempts are stored in Postgres (`LoginAttempts`), so the limit holds across Lambda instances. |
| Browser storage | The access token is kept in memory only. The refresh token is in `sessionStorage`, so it is gone when the tab closes. |

## Authorization

- **Every endpoint checks the role** with `[Authorize(Roles = ...)]`. A fallback policy requires sign-in on anything not explicitly public. Only `/auth/*` and `/health` are public.
- **No IDOR.** Every customer query filters by the signed-in customer's id. Asking for another customer's application, ticket or document returns 404, so its existence isn't revealed. Unit tests cover this (`OwnershipTests`).
- **Officers act only on what they've claimed.** The claim is an atomic `UPDATE ... WHERE AssignedOfficerId IS NULL`. Only the assigned officer can verify or reject documents or decide; anyone else gets 403.
- **Every status change goes through `StatusService`**, which enforces the allowed transitions. Rejecting or requesting information without a reason returns 400.

## Personal data

| Data | Protection |
|---|---|
| PAN and Aadhaar | Encrypted at rest with AES-GCM (key `Crypto:PiiKey` in SSM). Always masked in responses: PAN `XXXXXX234F`, Aadhaar `XXXX-XXXX-1234`. |
| Logs | Logs record ids, status codes and error types only, never request bodies, document contents or AI prompts. Unhandled errors return a generic ProblemDetails message without a stack trace. |
| KYC documents | Private S3 bucket with Block Public Access on. Upload and view links are presigned and expire after 5 minutes. |
| Upload checks | Only PDF, JPG and PNG, at most 5 MB. The presigned PUT signs both Content-Type and Content-Length, and `POST /kyc/documents` checks both again with an S3 HEAD request before saving. |
| Audit trail | Officer views of applications and documents, KYC decisions, status changes, ticket replies, AI analyses, customer assistant use and staff creation are written to `AuditLog`. Admins can read it. |

## AI and personal data

Both AI features follow the same rules:

1. **Mask before sending.** PAN, Aadhaar, phone numbers and email addresses are replaced by regex (`PiiMasking.MaskFreeText`) in everything sent to Jev or Gemini, including the officers' reasons. Names and ids are never included.
2. **Mask what comes back.** The customer assistant's answers are masked again before they reach the browser, in case a model repeats an identifier.
3. **Synthetic data only.** Gemini is on Google's free tier and AICredits keeps request logs for 7 days, so neither is acceptable for real customer data.
4. **No actions.** Neither assistant can change the account. The agent assistant only suggests; the agent edits and sends every reply. The customer assistant only answers; it can fill in a ticket form, but the customer sends it.
5. **Prompt injection.** Customer and ticket text is passed to the models as data, and the prompts tell the models to ignore instructions inside it. Because the models have no tools and see only one customer's own data, a successful injection could only change the wording of an answer.
6. **Limits.** The customer assistant allows 30 messages per customer per hour, counted in Postgres.
7. **Failures are contained.** Each model call has a timeout and one retry. Error logs record the HTTP status and error type only, because provider error messages can echo the request. Full provider error messages are logged only when `Ai:LogProviderErrors=true` is set locally.

## Infrastructure and secrets

- **No secrets in git.** Deployed secrets are in SSM Parameter Store as SecureString. Local secrets are in `dotnet user-secrets`. Demo sign-in details are written to the git-ignored `.dev/` folder. API keys are typed with hidden input by `scripts/ai-keys.sh`.
- **Least-privilege Lambda role:** `s3:GetObject` and `s3:PutObject` on the one bucket, `ses:SendEmail`, `ssm:GetParameter(s)` on `/bank-portal/*`, `kms:Decrypt` for SSM, and CloudWatch Logs. Migration and seed secrets are under `/bank-portal-ops/*`, which the Lambda cannot read.
- **Deploys without stored AWS keys.** GitHub Actions assumes an IAM role through OIDC. The role trusts only this repository's `main` branch and can only update this one function's code.
- **CORS** allows only the Vercel domain and `http://localhost:5173`. It is configured in ASP.NET only. The bucket has its own CORS rule.
- **Local-only adapters** (file storage, email outbox) refuse to start outside the Development environment.

## Known gaps (acceptable for a demo, not for production)

- The Lambda function URL is public with no WAF. Production would put API Gateway and AWS WAF in front of it.
- The login rate limit is per email and IP. There is no CAPTCHA or account lockout notification.
- There is no multi-factor authentication for staff accounts.
- Uploaded files are not virus-scanned.
- Audit rows are in the same database as application data and can be changed by anyone with database access. Production would ship them to append-only storage.
- The free-tier AI providers are not covered by a data-processing agreement.
