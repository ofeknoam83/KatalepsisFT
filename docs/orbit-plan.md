# Orbit: RIA and SMA accounts in Katalepsis Fund Terminal

Written 9 December 2026 for a demo on 10 December, as a plan; the boxes below are ticked as each item was built
and seen working in a browser. "Orbit" is the name of the Katalepsis RIA module; the plan first called it Advisor.

## What we are answering

Two comments from the call:

- Eaglebrook: a crypto SMA platform for RIAs. Advisers put clients into model portfolios, the coins sit in the
  client's own account at a custodian, and the platform rebalances and harvests tax losses. It has since added
  direct indexing on an S&P crypto top-10 index.
- Franklin Templeton's direct indexing for RIAs (Canvas): pick an index, apply each client's own rules
  (exclusions, caps, tax), run thousands of accounts.

The demo has to show that the Fund Terminal does this for digital assets: an RIA's whole book, a model library,
a client account that tracks an index under its own rules, tax-loss harvesting, and a rebalance that is checked,
approved and executed.

## What Katalepsis already has, and what it does not

Read at commit `9847e4f`.

| Piece | In Katalepsis `Horizen.Ria` | State |
|---|---|---|
| RIA firms with policy (approved models, restricted assets, fee) | yes | copy |
| Client accounts (Trust, IRA, Joint, Entity), custodian label, limits | yes | copy |
| Model library: 26 models (indexes, core allocations, rule-based, basis yield, covered calls, collars) | yes | copy |
| Model versions with approval | yes | copy |
| Target engine, drift, in band / at edge / out of band | yes | copy |
| Proposals: first investment, rebalance, liquidation; pre-trade checks; approval | yes | copy |
| Paper execution with slices and fills | yes | copy |
| Backtests against benchmarks | yes, none seeded | copy, then run on real prices |
| Offline demo data: 3 firms, 18 accounts, 78 weeks of history, proposals | yes | copy, rename |
| Per-client exclusions and maximum weights | yes, set once in the wizard | copy, make editable |
| Tax lots, realised gains, tax-loss harvesting | no | new |
| Direct-index view: client's index against the parent index | no | new |
| Client statement | no | new |
| Fee accrual or billing | fee is stored only | new, display only |
| Custody connection for client accounts | no (a label) | not in this plan |

The module was built isolated on purpose: its own tables and its own database context, and one folder
(`Integration/`) that touches the rest of Katalepsis. That is what makes a one-day move realistic.

## Approach

Copy the module whole into this repository as one new project, switch it to Postgres, give it this system's
sign-in and roles, and run it on paper only. Then add the three things Katalepsis does not have.

This reverses two lines of `docs/parity-plan.md` phase 4 ("the model library and backtests are not copied",
"one way to trade, not three"). For the demo the advisor workspace keeps its own paper executor. Moving its
orders onto this system's execution engine is the first job after the demo, not before it.

Rules, the same ones the module was built under:

1. New code lives in `src/KatalepsisFT.Orbit/`, `tests/KatalepsisFT.Orbit.Tests/`,
   `src/KatalepsisFT.Web/Orbit/` and `ClientApp/src/app/orbit/`.
2. Existing files get registration lines only: the solution, three project references, `Program.cs` of Web,
   Worker and Jobs, `app.routes.ts`, one group in the side menu, `render.yaml`.
3. Own tables, prefixed `orbit_`, with their own migration history. No existing table changes.
4. One setting, `ORBIT_ENABLED`. Off: no menu entry, the API answers 404, nothing runs. Rolling back is
   turning it off.
5. Paper only. Testnet and live modes are not offered; the wallet step of the account wizard is hidden.

## Stages

Each stage ends with the thing running locally, seen in a browser and screenshotted. Stage 1 alone is a
complete demo.

### Stage 1 — The module, moved

- [x] 1.1 New project `KatalepsisFT.Orbit`: Domain, Engine, Execution, Backtests, Demo copied, each file headed
      with its source path and commit; every change from the source is marked where it is made
- [x] 1.2 Postgres: Npgsql provider, `text` columns, a fresh initial migration, applied by the deploy job
- [x] 1.3 Request handlers: result types, current user and roles taken from this system (Admin, Trader, Viewer)
- [x] 1.4 Market data: Binance public (the host this system already uses), Deribit public; market caps from a
      stored supply table times Binance's prices, in place of the CoinMarketCap client. CoinGecko's free list
      was tried first and throttled after two calls, so it is only where the supply table came from
- [x] 1.5 Controllers under `api/orbit`, cookie sign-in, every change written to this system's audit trail
- [x] 1.6 Background work (paper executor, valuation, backtests) in the core worker
- [x] 1.7 The module's own tests run here, adapted where the port changed behaviour, plus tests of what is new
- [x] 1.8 Screens copied to `app/orbit/`, outside imports replaced, mounted at `/orbit`, "Orbit" group in the
      side menu
- [x] 1.9 Restyled to this system's look
- [x] 1.10 Example data loaded by the deploy job. Changed from Katalepsis: it stands on real prices and is
      settled against the live engine, so example accounts are valued and traded like any paper account
- [x] 1.11 Run through in the browser: overview, firm, account, model, approve a proposal, filled on paper,
      account valued again at once

### Stage 2 — Direct indexing, per client

- [x] 2.1 "Customise" on an account that follows an index model: leave assets out, cap a weight. The excluded
      weight goes to the rest of the index (the next asset in rank takes the place), not to cash
- [x] 2.2 The client's index next to the published index: weights side by side, holdings, active share and
      an expected tracking error from 90 days of returns; rules can be tried before they are saved
- [x] 2.3 A two-year backtest on real prices queued for every model when the example data is loaded

### Stage 3 — Tax lots and tax-loss harvesting

- [x] 3.1 Tax lots per account, written from every spot fill and seeded for the example accounts; sales close
      lots highest cost first and record what each realised, short and long term
- [x] 3.2 Tax card on the account: lots, losses available, realised this year, estimated saving at the
      account's own rates. Retirement accounts are shown as not taxable
- [x] 3.3 "Tax-loss harvest" proposal kind: sells loss lots and buys the same assets back at once, through the
      same checks, approval and executor as a rebalance
- [x] 3.4 Overview and firm pages: losses available across the book

### Stage 4 — What the client gets

- [x] 4.1 One-page client statement, printable: value, change against bitcoin, holdings against target,
      trading, tax position
- [x] 4.2 Platform fee shown as a yearly figure and as accrued this quarter, per firm. Nothing is billed

### Stage 5 — Ready to present

- [ ] 5.1 Pull request, CI green, merge, deploy, same run-through on the live site
- [ ] 5.2 Demo guide for the Orbit part: run of show, what to say, what not to click, what is not there

## Run of show the build is aimed at (about seven minutes)

1. Orbit overview: three RIAs, assets, how many accounts are off target, losses available to harvest.
2. One RIA: its clients, its policy, its fee.
3. Model library, then "Digital Asset Top 10": what it holds today, how it has done against bitcoin.
4. One client on that index: exclude two assets, cap bitcoin. The target changes while they watch.
5. Tax tab: lots, losses available. Harvest.
6. The proposal: orders, weights before and after, checks, approve. It fills on paper; the account is back
   on target.
7. The client statement.

## What will be true and must be said plainly

- Accounts, clients and firms are invented. Prices in backtests and previews are real.
- Trading is on paper. No client account is connected to a custodian; the custodian is a label.
- Backtests are hypothetical performance. Index membership before today uses today's ranking where history is
  missing, and the screen says so.
- The wash-sale rule does not cover directly held digital assets today, and a bill to extend it (H.R. 10357)
  was reported out of committee in September 2026. That is why buy-back timing is a setting. To be re-checked
  before anyone says it aloud.
- No billing, no household grouping, no client sign-in.

## Risks

| Risk | Answer |
|---|---|
| A large change goes to the live site the night before | Additive, behind one setting, own tables. Deployed tonight, not tomorrow morning |
| Stage 3 is new logic, not copied | It is cut first. Anything not seen working in a browser by the freeze stays hidden |
| Market-cap source fails during the demo | Stored fallback; the demo data itself needs no network |
| Two meanings of "SMA" in one product | The fund-style SMA stays where it is; advisor accounts are called "client accounts" |

## Not verified yet

- Nothing has run on Render. In particular Binance's futures address (funding rates, used by the models that
  hold perpetuals) cannot be reached from the build machine, so those models were settled locally without it.
- Models with options are shown as loaded: their example positions are named after invented contracts, so
  they are not valued live and no proposal should be generated for them in a demo.
- The wash-sale position is as reported in late 2026 and has to be re-checked before it is said aloud.

## After the demo

- Move Orbit's orders onto this system's execution engine (one way to trade), and its accounts into the
  fund screens (risk, liquidity, compliance screening).
- A custody connection per client account in place of the custodian label.
- A licensed history of market caps, so index backtests use the constituents of the day.
- Tax-aware rebalancing (choose which lots a rebalance sells), households, billing, client sign-in.
