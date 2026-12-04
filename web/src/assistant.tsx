import { useEffect, useRef, useState } from 'react'
import type { FormEvent } from 'react'
import { useNavigate } from 'react-router-dom'
import { api } from './api'
import type { AssistantReply, AssistantStart } from './api'
import { messageOf } from './ui'

type Turn = { role: 'customer' | 'assistant'; text: string }
const MAX_TURNS = 12 // the API accepts at most 12 messages per request
const MAX_CHARS = 1000

/** Customer assistant: explains status and next steps. It only answers; it never acts on the account. */
export function AssistantWidget() {
  const navigate = useNavigate()
  const [open, setOpen] = useState(false)
  const [start, setStart] = useState<AssistantStart | null>(null)
  const [turns, setTurns] = useState<Turn[]>([])
  const [suggested, setSuggested] = useState<string[]>([])
  const [ticket, setTicket] = useState<{ applicationId: string | null } | null>(null)
  const [input, setInput] = useState('')
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const logRef = useRef<HTMLDivElement>(null)
  const inputRef = useRef<HTMLTextAreaElement>(null)

  // Load greeting, insights and starter questions each time the panel opens (status may have changed).
  useEffect(() => {
    if (!open) return
    let live = true
    api.get<AssistantStart>('/assistant/start')
      .then((s) => { if (!live) return; setStart(s); if (turns.length === 0) setSuggested(s.suggestedQuestions) })
      .catch((e) => { if (live) setError(messageOf(e)) })
    inputRef.current?.focus()
    const esc = (e: KeyboardEvent) => { if (e.key === 'Escape') setOpen(false) }
    document.addEventListener('keydown', esc)
    return () => { live = false; document.removeEventListener('keydown', esc) }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [open])

  useEffect(() => { logRef.current?.scrollTo({ top: logRef.current.scrollHeight }) }, [turns, busy])

  const ask = async (question: string) => {
    const text = question.trim()
    if (!text || busy) return
    const next: Turn[] = [...turns, { role: 'customer', text }]
    setTurns(next); setInput(''); setError(''); setTicket(null); setBusy(true)
    try {
      // Send the most recent messages only, starting with a customer message.
      let recent = next.slice(-MAX_TURNS)
      if (recent[0]?.role === 'assistant') recent = recent.slice(1)
      const reply = await api.post<AssistantReply>('/assistant/chat', { messages: recent })
      setTurns([...next, { role: 'assistant', text: reply.reply }])
      setSuggested(reply.suggestedQuestions)
      setTicket(reply.suggestTicket ? { applicationId: reply.applicationId } : null)
    } catch (e) {
      setTurns(turns) // drop the unanswered question so the conversation keeps alternating
      setInput(text)
      setError(messageOf(e))
    } finally {
      setBusy(false)
    }
  }

  const submit = (e: FormEvent) => { e.preventDefault(); void ask(input) }

  const raiseTicket = () => {
    const lastQuestion = [...turns].reverse().find((t) => t.role === 'customer')?.text ?? ''
    const query = ticket?.applicationId ? `?applicationId=${ticket.applicationId}` : ''
    setOpen(false)
    navigate(`/app/tickets${query}`, { state: { subject: lastQuestion.slice(0, 120), body: lastQuestion } })
  }

  const reset = () => { setTurns([]); setTicket(null); setError(''); setSuggested(start?.suggestedQuestions ?? []) }

  return (
    <>
      <button className="assist-launch" aria-expanded={open} aria-controls="assistant-panel" onClick={() => setOpen(!open)}>
        {open ? 'Close assistant' : 'Ask the assistant'}
      </button>
      {open && (
        <section id="assistant-panel" className="assist" role="dialog" aria-label="Bank Portal assistant">
          <header className="assist-head">
            <div><span className="ai-tag">AI</span> <b>Assistant</b></div>
            <div>
              {turns.length > 0 && <button className="ghost small" onClick={reset}>New chat</button>}
              <button className="ghost small" aria-label="Close assistant" onClick={() => setOpen(false)}>Close</button>
            </div>
          </header>

          <div className="assist-log" ref={logRef} aria-live="polite">
            {start ? <p className="assist-msg bot">{start.greeting}</p> : !error && <p className="assist-msg bot muted">Loading…</p>}
            {start && start.insights.length > 0 && turns.length === 0 && (
              <div className="assist-insights">
                <div className="eyebrow">What to do next</div>
                <ul>{start.insights.map((i) => <li key={i}>{i}</li>)}</ul>
              </div>
            )}
            {turns.map((t, i) => <p key={i} className={`assist-msg ${t.role === 'customer' ? 'me' : 'bot'}`}>{t.text}</p>)}
            {busy && <p className="assist-msg bot muted">Thinking…</p>}
            {ticket && !busy && (
              <div className="assist-ticket">
                <span>A member of our support team can help with this.</span>
                <button className="small" onClick={raiseTicket}>Raise a support ticket</button>
              </div>
            )}
            {error && <p className="assist-error" role="alert">{error}</p>}
          </div>

          {suggested.length > 0 && !busy && (
            <div className="assist-chips" aria-label="Suggested questions">
              {suggested.map((q) => <button key={q} className="chip" onClick={() => void ask(q)}>{q}</button>)}
            </div>
          )}

          <form className="assist-form" onSubmit={submit}>
            <textarea
              ref={inputRef} rows={2} maxLength={MAX_CHARS} value={input} placeholder="Ask about your application or documents"
              aria-label="Your question" onChange={(e) => setInput(e.target.value)}
              onKeyDown={(e) => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); void ask(input) } }}
            />
            <button disabled={busy || !input.trim()}>Send</button>
          </form>
          <p className="assist-foot">AI answers can be wrong. Bank officers make every decision. Don't share your full PAN or Aadhaar number.</p>
        </section>
      )}
    </>
  )
}
