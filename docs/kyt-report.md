# Screening (KYT): report on what was built, and how to demo it without a provider sandbox

Written 8 December 2026 for branch `claude/blissful-gauss-a2hixt`. The plan this follows is `docs/kyt-plan.md`.

## Summary

- The fund terminal now screens addresses and transfers against sanctions lists, opens a review on anything
  flagged, raises an alert and keeps a record. This is phases 1 and 2 of the plan.
- **No provider sandbox will be open before the demo** (owner's decision, 8 December 2026). The demo therefore
  runs on public sanctions lists: OFAC's published list and the on-chain sanctions list. Every answer on screen is
  real and names its source. Nothing is mocked, and nothing is presented as Chainalysis.
- What the demo cannot show is tracing: where coins came from several steps back, a risk level, exposure by
  category. That is what a paid provider adds, and it plugs into the slot built here (phase 3).
- Checked against the real sources from the build environment. **Not yet run on Render.** Merging this branch to
  `main` releases it, so the first check there must be made before the meeting, not in it.

![The Compliance tab on a fund](kyt-compliance-tab.png)

## 1. What a user can do

| Action | Where | Who |
|---|---|---|
| Paste an address or a transaction hash and get an answer in seconds | Fund → Compliance, the check box | Admin |
| See every connected wallet's result, checked when it was connected and daily since | Fund → Compliance; Fund → Connections, under each address | Everyone |
| Review a flagged check: assign, comment, clear with a reason, escalate | Fund → Compliance, open the row | Admin |
| See the alert a flag raised, and that it closed on the decision | Alerts | Everyone |
| See who ran which check and who decided what | Audit trail | Admin |
| Remove the checks people ran by hand, and the alerts they raised, so a fund starts clean | Fund → Compliance, "Remove checks" above the list | Admin |

An answer is one of three:

| Answer | Means |
|---|---|
| **Sanctioned** | The address, or an address in the transfer, is on a list. The listed party, the list and the programme are named |
| **Not listed** | No address is on the lists that were read. It does not mean low risk, and the screen says so |
| **Could not screen** | A source did not answer. Never counted as clear; a flag already on record is kept |

Input that is neither an address nor a hash, or a hash no chain knows, is refused with a sentence and not recorded.

## 2. How it was checked

Tests: 601 pass in the whole solution, 68 of them new for screening, on recorded answers from each source
(`tests/KatalepsisFT.Venues.Tests/ScreeningSourceTests.cs`, `tests/KatalepsisFT.Web.Tests/Screening/ScreeningApiTests.cs`).

Against the real sources, from the application running in the build environment on 8 December 2026:

| Input | Result |
|---|---|
| OFAC's list, loaded on the first check | 1,065 addresses |
| `0x098B716B8Aaf21512996dC57EB0615e2383E2f96` | Sanctioned: listed by OFAC as Lazarus Group, programme DPRK3, and named by the on-chain list. A review opened and one critical alert was raised |
| A clean Ethereum address | Not listed |
| Bitcoin transfer `8425dc79625378ee7437b91771ad3aa237d6ccec566f8ad6c11121bee46660b7` | Sanctioned: one of its addresses is listed by OFAC |
| One real transfer each on Ethereum, Base and Tron | Not listed, with every address in the transfer shown |
| On Ethereum, after the code review's fixes: a plain send, a token transfer, a swap | The first two read completely; the swap is reported as not readable completely |
| A hash no chain knows | Refused, nothing recorded |
| An Ethereum wallet and a Bitcoin wallet connected to a manager | Result on Connections within one to five seconds |
| Escalating a flagged check on screen | The alert closed; the audit trail shows who escalated |
| The defi worker's round | List reloaded, both wallets checked again |

Not checked: anything on Render; "could not screen" against a real outage (tests only, since the sources were up).

## 3. The demo, without a sandbox

About four minutes, after step 14 of `docs/demo-guide.pdf` ("Connect its accounts"), on the SMA made in step 13.
Sign in as an Admin.

| # | Screen | What to do | The point to land |
|---|---|---|---|
| 15 | Connections, the wallet just added | Point at the tag under its address: "Not listed" | Every wallet is screened the moment it is connected, and daily after |
| 16 | Compliance → the check box | Paste `0x098B716B8Aaf21512996dC57EB0615e2383E2f96` | Sanctioned, with the listed party and the programme, in seconds |
| 17 | The same box | Paste `8425dc79625378ee7437b91771ad3aa237d6ccec566f8ad6c11121bee46660b7` | The same box takes a transaction and names which party in it is listed |
| 18 | The flagged check → open the row | Assign it, add a comment, escalate | A flag has an owner and a history |
| 19 | Alerts, then Audit trail | Show the critical alert and that it closed on the decision; then the record | The same inbox and the same record as the rest of the system |

**What to say when they ask.**

- *Is this Chainalysis?* "No. These are public sanctions lists: OFAC's, and the on-chain sanctions list. The
  screen names its sources. A tracing provider such as Chainalysis or Elliptic plugs into the same slot; that is
  the next phase."
- *Is "Not listed" the same as low risk?* "No, and the screen says so. It means none of these addresses is
  itself on a list. Tracing where the coins came from is the provider's work."
- *Does it stop a transfer?* "No. The system cannot move coins. It tells you before you accept or send."
- *Which chains?* "Addresses on EVM chains, Bitcoin, Tron and Solana. Transfers on seven EVM chains, Bitcoin and
  Tron."
- *How current is the list?* "Reloaded daily; the tab shows when each source was last read. When an address is
  listed later, earlier checks of it are flagged."

**Do not say** "risk score", "exposure" or "traced": none of them is on screen.

**Before the meeting.**

1. Merge and let the release finish (section 5).
2. On Render, run steps 16 and 17 once. The first check loads OFAC's list and takes a few seconds longer.
   Both inputs were listed on 8 December 2026; a list can change.
3. Those rehearsal checks stay on the tab, each with an open review and an alert. Press **Remove checks** above
   the list of checks and confirm: the checks made by hand go, with their history and the alerts they raised.
   The checks of connected wallets stay, and so does the audit trail, which gains one line saying who removed
   how many.
4. Connect the demo wallet in step 14 as the guide says; nothing more is needed for step 15.
5. Keep the address and the hash in a note ready to paste.

## 4. Limits

| Limit | Effect in a demo |
|---|---|
| Direct listing only, no tracing | Coins one step from a listed address read "Not listed". Use the two inputs above |
| Solana transfers are not read | Do not paste a Solana transaction; it is refused with a sentence |
| A transaction that calls a contract, other than a plain token transfer, reads "could not screen" unless a listed address is found: the contract can pass coins on to addresses the public nodes do not show. So does a transfer touching more than 60 addresses | Do not use a swap or a batch payment as an example. A plain send, a token transfer and any Bitcoin transaction are read completely |
| Free public nodes refuse some older transactions on BNB Chain, Base, Arbitrum and Optimism; a second node is asked | Prefer Ethereum or Bitcoin examples |
| The on-chain list does not exist on Base | Base addresses rest on OFAC's list alone; the answer says so |
| OFAC's file has no listing date | An answer names the party, list and programme, not a date |
| The alert measure is on a fund, not a sleeve or manager | None |
| Only OFAC's list and the on-chain list are read; EU, UK and UN lists are not | Say "OFAC" when asked which lists. Which lists the fund must use is a question for its compliance officer |

## 4a. After the code review

Copilot reviewed the pull request on 8 December 2026 and raised eleven points, and twice more on 9 December,
raising six and then three. All twenty were real and are fixed, each with a test. The ones that change what a user
sees:

- A contract call on an EVM chain is no longer read as complete (first row of the table above).
- A flag only the on-chain list gave is kept when that list cannot be asked on a later check.
- Two people deciding one review at the same moment: one decision is recorded, the other person is told.
- An earlier check involving an address listed later is found whichever process loaded the list, and is tried
  again every half hour for three days if it cannot be read.
- A flagged transfer that was already cleared or escalated is opened for review again when another of its
  addresses is listed.
- The Compliance tab no longer shows the last result of the previous fund after switching funds.

The rest close gaps a user would not have seen until they went wrong: a half-read OFAC file, an older copy of the
list saved over a newer one, two checks for one wallet, two default rules for one fund, a page that dropped
wallets behind many flags, a Solana address compared as a Bitcoin one, a check saved in the moment a new listing
was being matched, a finding dropped while its source was down, a malformed answer of the on-chain list read as
"no".

## 5. Release

- Merging to `main` releases to production when CI passes (`render.yaml`, `autoDeployTrigger: checksPass`).
- One migration, `20261208200757_Screening`: four new tables, nothing changed or dropped, so the two web
  instances can run old and new code side by side during the release.
- No new secret or setting. The sources need no key.
- The web service and the defi worker now call `treasury.gov`, and for transfers the public nodes, mempool.space
  and TronGrid already used for wallets. **Needs validation:** that these answer Render's addresses. If
  `treasury.gov` does not, every check reads "could not screen" and the tab shows the error beside the source.
- Rolling back is a Render rollback; the new tables are left in place and are harmless.

## 6. What is left

| # | What | Standing |
|---|---|---|
| 1 | A tracing provider (Chainalysis, or Elliptic) behind the same slot: risk level, categories, exposure | Proposed; waits on an API key, to be requested after the demo |
| 2 | Automatic screening of every deposit and withdrawal | Proposed; needs transfer records to carry hash, network and address |
| 3 | Demo guide pages with screenshots; a screening register as CSV | Proposed |
| 4 | Which sanctions lists besides OFAC's the fund must screen against | Open; for the fund's compliance officer or counsel |
