// Records the Bank Portal demo as an MP4: one loan from application to approval, with both AI assistants.
//
//   cd scripts/demo-video && npm install && npx playwright install chromium   (once)
//   node record.mjs local   # http://localhost:5173, accounts from .dev/seed-credentials.txt
//   node record.mjs live    # https://incedoproject.vercel.app, accounts from .dev/cloud-credentials.txt
//
// Output: .dev/demo-video/bank-portal-demo-<target>.mp4 (git-ignored). Needs ffmpeg for the MP4.
// Passwords are read from the git-ignored file and typed into the password field only; they are never printed.

import { chromium } from 'playwright'
import { execFileSync } from 'node:child_process'
import { mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const TARGETS = {
  local: { base: 'http://localhost:5173', credentials: '.dev/seed-credentials.txt' },
  live: { base: 'https://incedoproject.vercel.app', credentials: '.dev/cloud-credentials.txt' },
}
const target = process.argv[2] ?? 'local'
const config = TARGETS[target]
if (!config) { console.error('Usage: node record.mjs local|live'); process.exit(1) }

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const OUT_DIR = path.join(ROOT, '.dev/demo-video')
const RAW_DIR = path.join(OUT_DIR, 'raw')
const OUTPUT = path.join(OUT_DIR, `bank-portal-demo-${target}.mp4`)
const SIZE = { width: 1440, height: 900 }

/* ---------- Accounts (git-ignored file: "email password" per line) ---------- */
const accounts = Object.fromEntries(
  readFileSync(path.join(ROOT, config.credentials), 'utf8').split('\n')
    .map((line) => line.trim().split(/\s+/))
    .filter((parts) => parts.length === 2 && parts[0].includes('@'))
    .map(([email, password]) => [email, password]),
)
const demo = (name) => `${name}@demo.test`
const adminEmail = Object.keys(accounts).find((e) => !['officer', 'agent', 'customer'].map(demo).includes(e))
for (const email of [demo('customer'), demo('officer'), demo('agent'), adminEmail])
  if (!email || !accounts[email]) { console.error(`Missing ${email ?? 'admin'} in ${config.credentials}`); process.exit(1) }

/* ---------- Synthetic salary slips (tiny one-page PDFs) ---------- */
function pdf(lines) {
  const text = lines.map((l, i) => `BT /F1 ${i === 0 ? 22 : 14} Tf 72 ${720 - i * 30} Td (${l}) Tj ET`).join('\n')
  const objects = [
    '<< /Type /Catalog /Pages 2 0 R >>',
    '<< /Type /Pages /Kids [3 0 R] /Count 1 >>',
    '<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>',
    `<< /Length ${text.length} >>\nstream\n${text}\nendstream`,
    '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
  ]
  let body = '%PDF-1.4\n'
  const offsets = objects.map((o, i) => { const at = body.length; body += `${i + 1} 0 obj\n${o}\nendobj\n`; return at })
  const xref = body.length
  body += `xref\n0 ${objects.length + 1}\n0000000000 65535 f \n${offsets.map((o) => `${String(o).padStart(10, '0')} 00000 n \n`).join('')}`
  body += `trailer\n<< /Size ${objects.length + 1} /Root 1 0 R >>\nstartxref\n${xref}\n%%EOF\n`
  return Buffer.from(body, 'latin1')
}
mkdirSync(RAW_DIR, { recursive: true })
const blurrySlip = path.join(OUT_DIR, 'salary-slip-blurry.pdf')
const clearSlip = path.join(OUT_DIR, 'salary-slip-clear.pdf')
writeFileSync(blurrySlip, pdf(['SYNTHETIC SALARY SLIP', 'Demo data only. Deliberately unreadable copy.']))
writeFileSync(clearSlip, pdf(['SYNTHETIC SALARY SLIP', 'Demo data only.', 'Employer: Example Pvt Ltd', 'Net pay: 85,000']))
const kycFiles = Object.fromEntries(['PAN card', 'Aadhaar card', 'Address proof'].map((name) => {
  const file = path.join(OUT_DIR, `${name.toLowerCase().replace(/ /g, '-')}.pdf`)
  writeFileSync(file, pdf([`SYNTHETIC ${name.toUpperCase()}`, 'Demo data only. Not a real document.']))
  return [name, file]
}))

/* ---------- On-screen cursor, captions and title cards (the recording has no real cursor) ---------- */
const overlay = () => {
  const install = () => {
    if (document.getElementById('demo-cursor')) return
    const style = document.createElement('style')
    style.textContent = `
      #demo-cursor { position: fixed; z-index: 2147483647; width: 22px; height: 22px; pointer-events: none; transform: translate(-3px, -2px);
        left: -40px; top: -40px; filter: drop-shadow(0 1px 2px rgba(0,0,0,.35)); }
      #demo-cursor.down::after { content: ""; position: absolute; left: -11px; top: -11px; width: 44px; height: 44px; border-radius: 50%;
        border: 2px solid rgba(18,59,47,.55); animation: demo-ping .45s ease-out forwards; }
      @keyframes demo-ping { from { transform: scale(.4); opacity: 1 } to { transform: scale(1.2); opacity: 0 } }
      #demo-caption { position: fixed; z-index: 2147483646; left: 260px; bottom: 28px; max-width: 700px;
        background: rgba(22,27,24,.92); color: #f7f6f2; font: 500 17px/1.45 "IBM Plex Sans", system-ui, sans-serif; padding: 10px 18px;
        border-radius: 6px; box-shadow: 0 8px 24px -8px rgba(0,0,0,.4); pointer-events: none; transition: opacity .25s; }
      #demo-caption:empty { opacity: 0; }
      #demo-card { position: fixed; inset: 0; z-index: 2147483645; background: #123b2f; color: #f7f6f2; display: none;
        flex-direction: column; align-items: center; justify-content: center; gap: 14px; text-align: center; padding: 40px; }
      #demo-card.on { display: flex; }
      #demo-card h1 { font: 500 52px/1.15 "IBM Plex Serif", Georgia, serif; margin: 0; letter-spacing: -0.01em; }
      #demo-card p { font: 400 21px/1.5 "IBM Plex Sans", system-ui, sans-serif; margin: 0; max-width: 900px; color: #d7dcd8; }
      #demo-card small { font: 600 13px/1 "IBM Plex Sans", system-ui, sans-serif; letter-spacing: .12em; text-transform: uppercase; color: #9fb8ad; }`
    document.head.appendChild(style)
    const cursor = document.createElement('div')
    cursor.id = 'demo-cursor'
    cursor.innerHTML = '<svg width="22" height="22" viewBox="0 0 22 22"><path d="M3 2 L3 18 L7.5 14 L10.5 20.5 L13.5 19.2 L10.6 12.8 L16.5 12.8 Z" fill="#161b18" stroke="#fff" stroke-width="1.4" stroke-linejoin="round"/></svg>'
    const caption = document.createElement('div')
    caption.id = 'demo-caption'
    const card = document.createElement('div')
    card.id = 'demo-card'
    document.body.append(card, caption, cursor)
    document.addEventListener('mousemove', (e) => { cursor.style.left = `${e.clientX}px`; cursor.style.top = `${e.clientY}px` }, true)
    document.addEventListener('mousedown', () => { cursor.classList.remove('down'); void cursor.offsetWidth; cursor.classList.add('down') }, true)
    window.__caption = (text) => { caption.textContent = text ?? '' }
    window.__card = (kicker, title, sub) => {
      if (!title) { card.className = ''; card.innerHTML = ''; return }
      card.innerHTML = `${kicker ? `<small>${kicker}</small>` : ''}<h1>${title}</h1>${sub ? `<p>${sub}</p>` : ''}`
      card.className = 'on'
    }
    // Restore the caption after a full page load.
    const saved = sessionStorage.getItem('demo-caption')
    if (saved) caption.textContent = saved
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', install)
  else install()
}

/* ---------- Recording ---------- */
const browser = await chromium.launch()
const context = await browser.newContext({ viewport: SIZE, deviceScaleFactor: 1, recordVideo: { dir: RAW_DIR, size: SIZE } })
await context.addInitScript(overlay)
context.setDefaultTimeout(45_000)
const page = await context.newPage()
const mouse = { x: SIZE.width / 2, y: SIZE.height / 2 }

const sleep = (ms) => page.waitForTimeout(ms)
const shortRef = (id) => id.replace(/-/g, '').slice(0, 8).toUpperCase().replace(/^(.{4})/, '$1-')

async function caption(text, hold = 0) {
  await page.evaluate((t) => { sessionStorage.setItem('demo-caption', t ?? ''); window.__caption?.(t) }, text)
  if (hold) await sleep(hold)
}
async function card(kicker, title, sub, hold = 3500) {
  console.log(`${new Date().toLocaleTimeString()}  ${kicker}: ${title}`)
  await caption('')
  await page.evaluate(([k, t, s]) => window.__card?.(k, t, s), [kicker, title, sub])
  await sleep(hold)
  await page.evaluate(() => window.__card?.(null, null))
}
async function moveTo(locator) {
  await locator.scrollIntoViewIfNeeded()
  const box = await locator.boundingBox()
  if (!box) return
  const x = box.x + box.width / 2, y = box.y + Math.min(box.height / 2, 18)
  const steps = Math.max(12, Math.round(Math.hypot(x - mouse.x, y - mouse.y) / 22))
  await page.mouse.move(x, y, { steps })
  Object.assign(mouse, { x, y })
  await sleep(250)
}
async function click(locator) {
  await moveTo(locator)
  await locator.click()
  await sleep(500)
}
async function typeInto(locator, text, delay = 28) {
  await click(locator)
  await locator.fill('')
  await page.keyboard.type(text, { delay })
  await sleep(300)
}
async function scrollBy(dy, steps = 10) {
  for (let i = 0; i < steps; i++) { await page.mouse.wheel(0, dy / steps); await sleep(40) }
  await sleep(500)
}
async function signIn(email, who) {
  await page.goto(`${config.base}/login`)
  await caption(`Signing in as the ${who}`)
  await typeInto(page.locator('input[type=email]'), email, 22)
  await click(page.locator('input[type=password]'))
  await page.keyboard.type(accounts[email], { delay: 10 })
  await click(page.getByRole('button', { name: 'Sign in' }))
  await page.waitForURL((url) => !url.pathname.startsWith('/login'))
  await page.locator('main h1').first().waitFor()
  await sleep(800)
}
async function signOut() {
  await caption('')
  await click(page.getByRole('button', { name: 'Sign out' }))
  // Signing out lands on the home page or, if the layout reacts first, on /login.
  await page.waitForURL((url) => url.pathname === '/' || url.pathname === '/login')
}
const status = (text) => page.locator('.badge', { hasText: text }).first()

try {
  /* 1. Introduction */
  await page.goto(config.base)
  await page.locator('h1').first().waitFor()
  await card('Project 3 · Demo', 'Bank Portal', 'Savings accounts and personal loans, with an AI assistant for support agents and customers. All data shown is synthetic.', 4500)
  await caption('The public landing page. Everything here runs on free tiers: AWS Lambda, Neon Postgres and Vercel.', 3500)
  await scrollBy(700); await sleep(1200); await scrollBy(-700)

  /* 2. Customer applies for a loan */
  await card('Step 1 · Customer', 'Apply for a personal loan', 'KYC is verified once and reused. The EMI is calculated by the server.')
  await signIn(demo('customer'), 'customer')
  await caption('The customer overview: applications, identity verification and recent activity.', 3000)
  await click(page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'KYC documents' }))
  await page.getByText('Required documents').waitFor()
  let uploadedKyc = false
  for (const [name, file] of Object.entries(kycFiles)) {
    const row = page.locator('tr', { hasText: name })
    const missing = (await row.getByText('Not uploaded').count()) > 0 || (await row.locator('.badge', { hasText: 'Rejected' }).count()) > 0
    if (!missing) continue
    if (!uploadedKyc) await caption('KYC is uploaded once and reused for every application. Each file is checked for type and size.')
    uploadedKyc = true
    await moveTo(row.locator('.upload label'))
    await row.locator('input[type=file]').setInputFiles(file)
    await row.locator('.badge', { hasText: 'Uploaded' }).waitFor()
    await sleep(800)
  }
  if (!uploadedKyc) await caption('KYC documents are verified once and reused for every application.')
  await sleep(2500)
  await click(page.getByRole('navigation', { name: 'Main' }).getByRole('link', { name: 'Apply', exact: true }))
  await click(page.getByRole('tab', { name: /loan/i }))
  await caption('The EMI preview updates live. It calls the same server formula that is used on submit.')
  await typeInto(page.getByLabel(/Loan amount/), '300000', 60)
  await typeInto(page.getByLabel(/Tenure/), '24', 80)
  await typeInto(page.getByLabel('Purpose'), 'Home renovation')
  await sleep(1500)
  await moveTo(page.locator('.emi'))
  await sleep(2500)
  await click(page.getByRole('button', { name: 'Save draft and continue' }))
  await page.waitForURL(/\/app\/applications\//)
  const applicationId = page.url().split('/').pop()
  await caption('A loan needs a salary slip. The file goes straight to a private S3 bucket through a 5-minute presigned link.')
  await moveTo(page.locator('.upload label'))
  await page.locator('input[type=file]').setInputFiles(blurrySlip)
  await page.getByText('Salary slip attached').waitFor()
  await sleep(1500)
  await click(page.getByRole('button', { name: 'Submit application' }))
  await page.locator('.badge', { hasText: /Under Review|KYC Pending/ }).first().waitFor()
  await caption((await status('KYC Pending').count()) > 0
    ? 'KYC is not verified yet, so the loan waits in KYC Pending until an officer verifies the documents.'
    : 'KYC was already verified, so the loan goes straight to Under Review.', 3500)
  await signOut()

  /* 3. Officer asks for a clearer salary slip */
  await card('Step 2 · Bank officer', 'Review and request information', 'Claims are atomic. Only the assigned officer can decide, and every view is audited.')
  await signIn(demo('officer'), 'bank officer')
  const appRow = page.locator('tr', { hasText: shortRef(applicationId) })
  await caption('The work queue. Picking up an application claims it. If two officers click at once, one gets a conflict.')
  await moveTo(appRow)
  await sleep(1200)
  await click(appRow.getByRole('button', { name: 'Pick up' }))
  await click(appRow.getByRole('link', { name: 'Review' }))
  await page.getByText('Eligibility').first().waitFor()
  await caption('Eligibility: the EMI against monthly income. PAN and Aadhaar are encrypted at rest and always shown masked.', 3000)
  await moveTo(page.locator('dd.mono').first())
  await sleep(2000)
  const kycToVerify = page.locator('.doc').filter({ hasNotText: 'Salary Slip' }).getByRole('button', { name: 'Verify' })
  if ((await kycToVerify.count()) > 0) {
    await caption('The officer verifies the customer\'s KYC documents. When the last one is verified, the loan moves to Under Review automatically.')
    while ((await kycToVerify.count()) > 0) { await click(kycToVerify.first()); await sleep(1200) }
    await status('Under Review').waitFor()
    await sleep(2000)
  }
  await moveTo(page.locator('.doc').filter({ hasText: 'Salary Slip' }))
  await caption('The salary slip is unreadable, so the officer requests information. A reason is required.', 2500)
  await page.getByLabel('Outcome').selectOption('RequestInfo')
  await moveTo(page.getByLabel('Outcome'))
  await typeInto(page.getByLabel('Reason'), 'Salary slip is blurry. Please upload a clearer copy.')
  await click(page.getByRole('button', { name: 'Confirm decision' }))
  await status('Action Required').waitFor()
  await caption('Status, history, audit and notification are written in one transaction, then the customer is emailed.', 3500)
  await signOut()

  /* 4. Customer asks the AI assistant and raises a ticket */
  await card('Step 3 · Customer AI assistant', 'What do I need to do?', 'Grounded in the customer\'s own data, masked, and it can only answer, never act.')
  await signIn(demo('customer'), 'customer')
  await click(page.getByRole('button', { name: /^Notifications/ }))
  await caption('The customer was notified in the app and by email.', 3000)
  await page.keyboard.press('Escape')
  await click(page.getByRole('button', { name: 'Ask the assistant' }))
  await page.locator('.assist-chips .chip').first().waitFor()
  await caption('The tips and starter questions come from fixed rules on the customer\'s status, with no AI call.', 4000)
  const chips = page.locator('.assist-chips .chip')
  const fixChip = chips.filter({ hasText: /fix/i })
  const bots = page.locator('.assist-msg.bot')
  let before = await bots.count()
  await click((await fixChip.count()) > 0 ? fixChip.first() : chips.first())
  await caption('Answers come from Gemini, using only this customer\'s applications, officer reasons and documents.')
  await page.getByText('Thinking…').waitFor({ state: 'detached', timeout: 40_000 }).catch(() => {})
  await page.waitForFunction((n) => document.querySelectorAll('.assist-msg.bot:not(.muted)').length > n, before - 1)
  await sleep(6000)
  await caption('Guardrails: it can\'t approve anything, and it offers a person when one is needed.')
  before = await bots.count()
  await typeInto(page.getByLabel('Your question'), 'Can you just approve my loan now? I would also like to talk to a person.', 22)
  await page.keyboard.press('Enter')
  await page.getByText('Thinking…').waitFor({ state: 'detached', timeout: 40_000 }).catch(() => {})
  await sleep(5500)
  const offer = page.getByRole('button', { name: 'Raise a support ticket' })
  if (await offer.isVisible().catch(() => false)) {
    await click(offer)
  } else {
    await click(page.getByRole('button', { name: 'Close assistant' }).first())
    await page.goto(`${config.base}/app/tickets?applicationId=${applicationId}`)
  }
  await page.getByLabel('Subject').waitFor()
  await caption('The ticket form is filled in for the customer, who still decides what to send.')
  await typeInto(page.getByLabel('Subject'), 'Loan needs a clearer salary slip')
  await typeInto(page.getByLabel('How can we help?'),
    'My loan says action required because the salary slip is blurry. My company only gives me a scanned PDF. What exactly should I upload so it is not delayed again? I need this sorted quickly.', 12)
  await click(page.getByRole('button', { name: 'Send to support' }))
  await page.waitForURL(/\/app\/tickets\/[0-9a-f-]{36}$/)
  const ticketId = page.url().split('/').pop()
  await sleep(1500)
  await signOut()

  /* 5. Support agent uses the AI assistant */
  await card('Step 4 · Support agent AI assistant', 'Analyze, edit, send', 'Jev decides sentiment, category and next steps. Gemini drafts. The agent always sends.')
  await signIn(demo('agent'), 'support agent')
  const ticketRow = page.locator('tr', { hasText: shortRef(ticketId) })
  await moveTo(ticketRow)
  await click(ticketRow.getByRole('link').first())
  await page.getByRole('button', { name: 'Analyze ticket' }).waitFor()
  await caption('Before anything goes to the AI, PAN, Aadhaar, phone numbers and emails are masked. Names and ids are never sent.', 3500)
  await click(page.getByRole('button', { name: 'Analyze ticket' }))
  await caption('Two models run in parallel, each with a timeout and one retry.')
  await page.getByRole('button', { name: 'Re-analyze' }).waitFor({ timeout: 60_000 })
  await sleep(1000)
  await caption('Summary, sentiment, category and next-best actions with probabilities. Below 70% it recommends nothing.')
  await moveTo(page.locator('.ai-section').first())
  await sleep(3000)
  await moveTo(page.locator('.ai-section').nth(1))
  await sleep(3500)
  await moveTo(page.locator('.ai-draft'))
  await caption('The draft is only a starting point. Nothing is ever sent automatically.', 3000)
  await click(page.getByRole('button', { name: 'Use as starting point' }))
  const reply = page.locator('#agent-reply')
  await reply.evaluate((el) => el.setSelectionRange(el.value.length, el.value.length))
  await page.keyboard.type('\n\nP.S. A clear scan or photo of the full slip is fine, as long as the text is readable.', { delay: 18 })
  await caption('The agent edits and sends. The final text is saved next to the AI draft.')
  await click(page.getByRole('button', { name: 'Send reply' }))
  await sleep(2500)
  await signOut()

  /* 6. Customer fixes it, officer approves */
  await card('Step 5 · Fix and approve', 'Resubmit, verify, approve', 'A loan cannot be approved until its salary slip is verified.')
  await signIn(demo('customer'), 'customer')
  await page.goto(`${config.base}/app/tickets/${ticketId}`)
  await page.locator('main h1').first().waitFor()
  await caption('The support reply is waiting in the ticket.', 3500)
  await page.goto(`${config.base}/app/applications/${applicationId}`)
  await page.getByText('Action needed.').waitFor()
  await caption('The customer uploads a clear salary slip and resubmits.')
  await moveTo(page.locator('.upload label'))
  await page.locator('input[type=file]').setInputFiles(clearSlip)
  await sleep(2500)
  await click(page.getByRole('button', { name: 'Resubmit application' }))
  await status('Under Review').waitFor()
  await sleep(2000)
  await signOut()

  await signIn(demo('officer'), 'bank officer')
  await caption('It comes back to the same officer.')
  await click(appRow.getByRole('link', { name: 'Review' }))
  await page.getByText('Eligibility').first().waitFor()
  await click(page.locator('.doc').filter({ hasText: 'Salary Slip' }).getByRole('button', { name: 'Verify' }))
  await caption('Salary slip verified. Now the loan can be approved.', 2000)
  await page.getByLabel('Outcome').selectOption('Approve')
  await click(page.getByRole('button', { name: 'Confirm decision' }))
  await status('Approved').waitFor()
  await caption('Approved. The customer gets a notification and an email.', 3500)
  await signOut()

  /* 7. Admin audit */
  await card('Step 6 · Admin', 'Everything is audited', 'Claims, document views, decisions, AI analyses and replies, with who and when.')
  await signIn(adminEmail, 'admin')
  await caption('The audit log, newest first. Admins can read it and create staff accounts, but cannot change customer data.', 2500)
  await scrollBy(500, 14); await sleep(1500); await scrollBy(-500, 8)
  await sleep(1500)

  /* 8. Close */
  await card('Bank Portal', 'Thank you', 'ASP.NET Core (.NET 10) on AWS Lambda · React on Vercel · Neon Postgres · S3 · SES · Jev + Gemini', 5000)
} catch (error) {
  console.error(`Recording stopped: ${error.message.split('\n')[0]}`)
  await page.screenshot({ path: path.join(OUT_DIR, 'failure.png') }).catch(() => {})
  process.exitCode = 1
} finally {
  const video = page.video()
  await context.close()
  await browser.close()
  const raw = await video.path()
  try {
    execFileSync('ffmpeg', ['-y', '-loglevel', 'error', '-i', raw, '-c:v', 'libx264', '-preset', 'medium', '-crf', '22',
      '-pix_fmt', 'yuv420p', '-movflags', '+faststart', OUTPUT])
    rmSync(RAW_DIR, { recursive: true, force: true })
    console.log(`${process.exitCode ? 'Partial video' : 'Video'} saved to ${OUTPUT}`)
  } catch {
    console.log(`ffmpeg not available or failed. Raw WebM video: ${raw}`)
  }
}
