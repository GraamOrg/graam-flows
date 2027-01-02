<p align="center">
  <img src="graam-logo.png" alt="Graam — Structured Credit for the Agentic Era" width="150">
</p>

graam-flows is the source-available cashflow engine behind [Graam](https://graam.ai) and the [Deal Model Library](https://github.com/GraamOrg/deal-model-library), a public library of more than 8,000 deal models that run on it.

It provides a deterministic, auditable engine for running structured credit deals — from collateral projections through waterfall execution to bond analytics.

The goal is to move structured credit away from encrypted deal files and fragmented spreadsheet models toward a shared, executable representation of a deal.

Read more: [From CDI Files to Executable Deals](https://medium.com/@shariff.elkordy/from-cdi-files-to-executable-deals-open-sourcing-the-execution-layer-of-structured-credit-and-abf-ba17a56ee27c)

## Why this exists

Structured credit workflows today rely heavily on spreadsheets and fragmented models. Deals are often re-built independently by each party, introducing inconsistencies and operational risk.

graam-flows provides a single, executable representation of a deal that can be:
- run consistently across parties
- validated deterministically
- reused without re-building

This is a step toward making structured credit programmable.

## Deals to run on it

The [Deal Model Library](https://github.com/GraamOrg/deal-model-library) holds cashflow models of public deals: agency CMOs and credit risk transfer, conduit CMBS, auto loans and leases, and student loans. Each model comes with its tie-out, a row-by-row comparison of this engine's output with the numbers the deal's offering document prints.

It is the quickest way to see the engine run a real deal. The library's README shows how to fetch one deal, start the engine, [rebuild its tie-out](https://github.com/GraamOrg/deal-model-library#check-a-tie-out-yourself) and [print its cashflows](https://github.com/GraamOrg/deal-model-library#run-a-deal-and-print-its-cashflows).

## Relationship to Graam

graam-flows is the execution layer. [Graam](https://graam.ai) builds on top of it with:
- AI-driven deal structuring
- document parsing and generation
- end-to-end workflows for issuers and investors

This repository focuses on the deterministic modeling layer.

## How it works

```mermaid
graph LR
    Input["User Query / Prospectus"] --> Agent["Graam Agent"]
    Agent -->|Deal DSL| D
    Agent -->|Program + series| R
    subgraph graam-flows
        D["Collateral Engine"] -->|pool cashflows| E["Waterfall Engine"]
        R["Revolving Engine"]
        E -->|tranche cashflows| F["Pricing Engine"]
        R -->|series cashflows| F
    end
    F --> Output["Price / Yield / Spread / WAL"]
```

## What it does

graam-flows has four engines. They can be used together or independently: project a pool, run it through a waterfall, price the tranches — or call any one of them on its own.

1. **Collateral engine** — projects loan-level or rep-line cashflows from asset data and assumptions.
   - Rate types: fixed, ARM/hybrid (reset off a supplied forward curve), step-rate; amortizing, interest-only, balloon, bullet and PIK.
   - An asset can state its own scheduled payments, a fixed monthly principal amount, its own payment calendar, and Actual/360 accrual.
   - Prepayments as `CPR`, `SMM`, `PSA` (each asset on its own age), `ABS` (% of original balance) or `CPY` (prepaying from the month call protection ends); defaults as `CDR`, `MDR` or `ORIGMDR`.
   - Severity as a percent or as a dollar loss per period; delinquency on current or original balance; advancing; recovery lag.
   - Prepayment penalty schedules, and reinvestment of proceeds into new collateral from templates during a reinvestment period.
2. **Waterfall engine** — distributes collateral cashflows across classes according to the deal's priority of payments, period by period: interest, principal, shortfalls, write-downs and write-ups, reserve and expense flows, triggers, and the balance of every class.
3. **Revolving engine** — revolving trusts with several series over one pool: credit card master trusts (revolving, accumulation and amortization phases, principal and excess sharing, de-linked notes), installment pools valued at the present value of their remaining payments, and amortizing owner trusts. Forecasts from a statement date, or replays printed monthly figures and forecasts on from there.
4. **Pricing engine** — price, yield, Z-spread, discount margin, modified duration, WAL and accrued interest from any cashflow stream against a term structure, with the common day counts (`30/360`, `30/360 SIA`, `30/360E`, `Actual/360`, `Actual/365`, `Actual/Actual`) and compounding conventions.

Runs are deterministic: the same request returns the same answer on any day and any machine. A request the engine cannot model correctly is refused with a reason, not run on a guess.

## Supported deal types

| Family | What the engine models |
|---|---|
| **Auto ABS / consumer installment** | Sequential and turbo structures, OC targets with yield supplement OC schedules, reserve accounts, OC release to the certificate |
| **Private-label RMBS (non-QM, prime)** | Shifting interest, net WAC caps and cap carryover, trigger-dependent structures, excess-spread strips, step-up coupons, losses realized on liquidation, optional redemption |
| **Credit risk transfer (CRT)** | Reference-pool deals: guaranteed interest, supplemental reduction, modification losses, computed variables, exchangeable (MACR) classes (e.g. STACR) |
| **Agency CMO** | PAC/support, accrual (Z) classes and accretion-directed classes, fixed-share principal splits, notional IO classes, exchangeable (MX) combinations, several Security Groups each paid from its own collateral, groups backed by classes of other deals (re-REMICs), run as nested waterfalls |
| **CMBS** | Balloon loans on their own schedules, Actual/360 loans, interest reserve, prepayment penalties paid to IO classes, loan-specific certificates |
| **CLO** | OC/IC coverage tests with interest-to-principal diversion, reinvestment, deferrable notes, incentive fee above a hurdle IRR, quarterly payment calendars |
| **Credit card / revolving** | Master trusts and owner trusts on the revolving engine (`POST /api/revolving`) |

## Quick start

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

### Build and test

```sh
dotnet build
dotnet test
```

### Run the API

```sh
dotnet run --project src/GraamFlows.Api
```

The API starts on `http://127.0.0.1:5200` with Swagger UI at `/swagger`. It binds to `$PORT` when set.

### Security

A waterfall request's formulas are compiled and run as C# inside the API process, so anyone who can send a request to the API can run code on its host. Expose it only to callers you trust.

| Variable | Effect |
|---|---|
| `BIND_ADDRESS` | Address to listen on. Default `127.0.0.1`: only this machine can reach the API. |
| `GRAAMFLOWS_API_TOKEN` | When set, every route except `/health` and `/swagger` requires `Authorization: Bearer <token>`. Without it, any other route returns `401`. |
| `GRAAMFLOWS_ALLOW_UNAUTHENTICATED` | `true` lets the API listen on a non-loopback address with no token. Without it (or a token), the API refuses to start there. Set it only when the port is published to the host's loopback alone. |
| `CORS_ALLOWED_ORIGINS` | Comma-separated origins a browser may call the API from. If unset, only the `Development` environment allows every origin. |

### Docker

Published images are on Docker Hub as [`rusted26/graam-flows`](https://hub.docker.com/r/rusted26/graam-flows/tags), one tag per build. To run one instead of building, skip the `docker build` below and put `rusted26/graam-flows:<tag>` in place of `graam-flows` at the end of the `docker run` line.

Inside a container the API must listen on `0.0.0.0` to be reachable through a published port, so give it a token:

```sh
docker build -t graam-flows .
docker run -p 127.0.0.1:5200:5200 -e BIND_ADDRESS=0.0.0.0 -e GRAAMFLOWS_API_TOKEN="$(openssl rand -hex 32)" graam-flows
```

With `--network host`, the default `127.0.0.1` already keeps the API on the host's loopback and needs no token. The image runs as a non-root user.

### Run the CLI

Both commands take a deal model (or a run file, below) as a positional argument:

```sh
# project a deal and export the cashflows to Excel
dotnet run --project src/GraamFlows.Cli -- run path/to/deal.json

# validate the deal's WAL against its published decrement table
dotnet run --project src/GraamFlows.Cli -- wal-tests path/to/deal.json --verbose
```

`samples/reinvesting_deal.json` is a complete deal model to try `run` on (it carries no decrement table, so `wal-tests` has nothing to score).

`wal-tests` strikes the grid entirely from the deal model — nothing is taken from the clock, so
two runs of the same file on different days give the same answer. Three fields decide the basis:

| Field | Meaning |
|---|---|
| `firstPaymentDate` (deal level) | First distribution date, when the tranches carry only a `payDay`. Per-tranche `firstPayDate` wins; `closingDate` is the last resort. A deal that states none of the three is rejected rather than anchored to today. |
| `walScenarios.assumptions.prepaymentType` | `CPR` (% of current balance — the default, and what RMBS decrement tables are struck in), `ABS` (% of original balance, the auto-ABS convention), `PSA` or `CPY`. |
| `walScenarios.assumptions.callTriggers` | Names of the triggers the "to redemption date" column is struck to; the run stops at whichever fires first. Omitted, a dated `DATE_TERMINATION` redemption is used when the deal declares one, else the `COLLATERAL_VALUE` clean-up. |

#### Run files

Both commands also take a **run file**: the exact requests a caller sent this engine's HTTP API
for one deal, so a local run is the same run rather than a rebuild of it. The CLI binds each body
the way the API does (snake_case keys rewritten, the API's JSON options) and passes it through the
`CalcCollateral` and `Waterfall` controllers in-process, then fills the waterfall's
`collateralCashflows` from the collateral response, as the caller did.

```jsonc
{
  "graamflowsRun": 1,
  "dealName": "…", "collateralDate": "2026-10-19",
  "calcCollateral": { /* POST /api/CalcCollateral body shared by every scenario */ },
  "waterfall":      { /* POST /api/Waterfall body, without collateralCashflows */ },
  "walField": "balanceWal", "walTolerance": 0.15, "walDiffDecimals": 3,
  "scenarios": [{
    "name": "walToMaturity 25 CPY", "basis": "walToMaturity", "speed": 25, "prepaymentType": "CPY",
    "calcCollateral": { /* top-level keys that differ, e.g. assumptions */ },
    "waterfall":      { /* e.g. triggerForecasts */ },
    "collateralAdjustments": [{ "row": 9, "add": { "interest": 1250.0 } }],  // optional
    "expectedWal":  { "A1": 2.81 },   // published, scored at walTolerance
    "referenceWal": { "A1": 2.8397 }  // what the caller's own run of this request reported
  }]
}
```

```sh
# every scenario: published cells within the tolerance, and the caller's run reproduced (0.001y)
dotnet run --project src/GraamFlows.Cli -- wal-tests path/to/run.json

# one scenario's cashflows to Excel; --cpr/--cdr/--sev/--dq replace its deal-level speeds
dotnet run --project src/GraamFlows.Cli -- run path/to/run.json --scenario "walToMaturity 25 CPY"
```

`walField` names the tranche-summary WAL the figures are stated in: `balanceWal` (the default: balance
changes, a rise netted off), `netReductionWal` (falls in the balance only, as agency REMIC supplements
define it for classes that accrete) or `wal` (principal paid).

`collateralSubgroups` (top level, or per scenario to replace it) maps each subgroup to its group,
`{"2A": "2"}`, for a deal that pays a group by subgroup (`SUBGROUP_SPLIT`): a collateral row
projected under subgroup `2A` is posted as a row of group `2` stating `subgroup: "2A"`, before any
adjustment. `collateralAdjustments` are amounts the caller added to the engine's collateral rows between the
two calls; a scenario whose caller changed the rows in any other way carries the rows themselves
as `collateralCashflows`, and they are distributed as given. `--cpr` is refused on a scenario that
sets a speed per asset, since those vectors were derived from the scenario's own speed.

## API usage

| Endpoint | What it does |
|---|---|
| `POST /api/calccollateral` | Project pool cashflows from assets and assumptions |
| `POST /api/waterfall` | Distribute collateral cashflows across a deal's classes |
| `POST /api/pricing` | Bond analytics from a cashflow stream |
| `POST /api/revolving` | Run a revolving trust: a program, its series, and the pool they share |
| `POST /api/revolving/pool` | Run an installment pool alone: its monthly roll and present value |

The API accepts both `camelCase` and `snake_case` JSON keys. A refused request returns `400` with an `error` that says why.

### Collateral projection

`POST /api/calccollateral` projects loan pool cashflows from asset data and assumptions.

```json
{
  "projectionDate": "2024-01-25",
  "assets": [
    {
      "assetName": "Pool",
      "interestRateType": "FRM",
      "originalDate": "2023-06-01",
      "originalBalance": 100000000,
      "originalInterestRate": 6.5,
      "currentInterestRate": 6.5,
      "originalAmortizationTerm": 72,
      "currentBalance": 95000000,
      "serviceFee": 1.0
    }
  ],
  "assumptions": {
    "cpr": 6.0,
    "cdr": 1.0,
    "severity": 40.0,
    "prepaymentType": "CPR"
  }
}
```

Rates are percents (`cdr: 10` is 10%). Each assumption can be a constant, a per-period vector (`cprVector: [6.0, 7.0, 8.0, ...]`), or a ramp string (`cprVectorStr: "1.0R12,6.0"`).

| Field | Values |
|---|---|
| `prepaymentType` | `CPR` (default), `SMM`, `PSA`, `ABS`, `CPY` |
| `defaultType` | `CDR` (default), `MDR`, `ORIGMDR` |
| `severityType` | `Pct` (default), or `LossAmount`: the severity is a dollar loss per period, spread over that period's defaults |
| `delinquencyType` | `PctCurrBal` or `PctOrigBal` |
| `recoveryLag` | Months from default to recovery |

The response says which convention each run applied (`prepaymentResolution`, `delinquencyResolution`, `severityResolution`), and which index each floating asset priced on (`marketRateResolution`): a floating index the caller did not supply is refused, never assumed.

### Pricing and analytics

`POST /api/pricing` computes bond analytics from a cashflow stream.

```json
{
  "cashflows": [
    { "date": "2024-02-25", "interest": 333333, "principal": 1500000, "balance": 98500000 },
    { "date": "2024-03-25", "interest": 328333, "principal": 1500000, "balance": 97000000 }
  ],
  "params": {
    "inputType": "price",
    "inputValue": 99.5,
    "settleDate": "2024-01-25",
    "balance": 100000000,
    "dayCount": "30/360",
    "compounding": "SemiAnnual"
  },
  "rates": [[0.5, 5.0], [1.0, 4.8], [2.0, 4.6], [5.0, 4.5], [10.0, 4.4]]
}
```

Input types: `price` (solve for yield/spread), `yield` (solve for price), `spread` (solve for price from Z-spread). Returns price, yield, Z-spread, discount margin, modified duration, WAL, and accrued interest. The `rates` array provides a term structure as `[term_years, rate_percent]` pairs for spread and duration calculations. A yield the solver cannot find is refused by name rather than returned as a sentinel.

### Waterfall execution

`POST /api/waterfall` distributes collateral cashflows across tranches and returns tranche-level cashflows.

```json
{
  "projectionDate": "2024-01-25",
  "collateralCashflows": [
    {
      "cashflowDate": "2024-02-25",
      "groupNum": "1",
      "beginBalance": 100000000,
      "scheduledPrincipal": 1000000,
      "unscheduledPrincipal": 500000,
      "interest": 666667,
      "netInterest": 585417,
      "serviceFee": 81250,
      "defaultedPrincipal": 0,
      "recoveryPrincipal": 0
    }
  ],
  "deal": {
    "dealName": "EXAMPLE-2024-1",
    "waterfallType": "ComposableStructure",
    "interestTreatment": "Collateral",
    "closingDate": "2024-01-25",
    "tranches": [
      {
        "trancheName": "A",
        "originalBalance": 80000000,
        "couponType": "Fixed",
        "fixedCoupon": 5.0,
        "firstPayDate": "2024-02-25",
        "legalMaturityDate": "2030-01-25",
        "dayCount": "30/360",
        "cashflowType": "PI",
        "trancheType": "Offered",
        "payDay": 25,
        "payFrequency": 12
      },
      {
        "trancheName": "B",
        "originalBalance": 20000000,
        "couponType": "Fixed",
        "fixedCoupon": 6.0,
        "firstPayDate": "2024-02-25",
        "legalMaturityDate": "2030-01-25",
        "dayCount": "30/360",
        "cashflowType": "PI",
        "trancheType": "Offered",
        "payDay": 25,
        "payFrequency": 12
      }
    ],
    "unifiedWaterfall": {
      "executionOrder": [
        "INTEREST",
        "PRINCIPAL_SCHEDULED",
        "PRINCIPAL_UNSCHEDULED",
        "WRITEDOWN"
      ],
      "steps": [
        {
          "type": "INTEREST",
          "structure": { "type": "SEQ", "tranches": ["A", "B"] }
        },
        {
          "type": "PRINCIPAL",
          "source": "scheduled",
          "default": { "type": "SEQ", "tranches": ["A", "B"] }
        },
        {
          "type": "PRINCIPAL",
          "source": "unscheduled",
          "default": { "type": "SEQ", "tranches": ["A", "B"] }
        },
        {
          "type": "WRITEDOWN",
          "structure": { "type": "SEQ", "tranches": ["B", "A"] }
        }
      ]
    }
  }
}
```

Required fields to note:

- **`collateralCashflows[].groupNum`** must match the group emitted by the unified waterfall (`"1"` by default). The default on `PeriodCashflowDto` is `"0"`, which will cause every PayRule to be skipped.
- **`collateralCashflows[].netInterest`** drives tranche interest distribution; `interest` alone is not used. When chaining from `/api/calccollateral`, both fields are populated automatically.
- **`deal.closingDate`** seeds `FirstSettleDate` on each tranche and anchors first-period accrual. Without it, accrual days collapse to zero for `interestTreatment: "Collateral"`. A class can state its own accrual start (`firstSettleDate`): the date its document's first accrual period begins. That period ends `payDelay` days before the first payment date, so a class paid July 25 for the month of June states `2026-06-01` and `payDelay: 24` and accrues 30 days. The engine does not shorten a long first period: a deal that closes months before it first pays accrues from closing, and states `firstPeriodCollateralPolicy: "Fold"` so the same months of collections fund it.
- **`tranche.payFrequency`** is **payments per year** (12 = monthly, 4 = quarterly, 2 = semi-annual, 1 = annual), not months between payments. It must match the cadence of `collateralCashflows`; `/api/calccollateral` emits monthly cashflows, so tranches should use `12`. The default is `12`.

Optional request flags:

- `reportCashLedger: true` adds a `cashLedger` section that checks the run's cash against itself, step by step. See [docs/cash-ledger.md](docs/cash-ledger.md).
- `includeCollateralCashflows: true` returns the collateral the waterfall distributed (and any reinvestment purchases).
- `triggerForecasts` forces a trigger's pass/fail state by period.

## Deal definition

Deals can be defined using the **unified waterfall** format (recommended) or the lower-level **PayRules DSL**.

### Tranches

| Field | Values |
|---|---|
| `couponType` | `Fixed`, `Floating` (index + `floaterSpread`), `TrancheWac`, `Formula` (`couponFormula`), `ExcessInterest`, `Residual` |
| `cashflowType` | `PI`, `IO`, `PO` |
| `trancheType` | `Offered`, `Exchanged`, `Reference`, `Certificate`, `ResidualInterest`, `CapFundsReserve`, `OfferedCapFundsReserve` |
| `payFrom` | How the class is paid in the engine's own terms: `Sequential`, `ProRata`, `Accrual` (a Z class), `Exchange`, `Notional`, `ExcessServicing`, `Residual`, `Expense`, `Group`, `Rule` |
| `notionalReference` / `classReference` | The classes an IO class's notional, or an exchange class's components, follow |
| `reserveConfig` | A reserve account's target: a percent of a base or of the cut-off pool, optionally capped at the note balance |

### Unified waterfall

The unified waterfall is a steps-based format where each step defines how a specific cashflow type is distributed. Step types:

| Step | Description |
|---|---|
| `EXPENSE` | Deal expense payments (trustee, servicer, senior fees) |
| `INTEREST` | Interest distribution to tranches |
| `PRINCIPAL` | Principal distribution, by `source`: `scheduled`, `unscheduled`, `recovery` (named in the order as `PRINCIPAL_SCHEDULED`, `PRINCIPAL_UNSCHEDULED`, `PRINCIPAL_RECOVERY`) |
| `ACCRUAL` | Turns the accrual (Z) classes' coupon into balance and pays it as principal to the classes it is directed to |
| `PREPAYMENT_PENALTY` | Pays the collateral's prepayment penalties to the classes named, by share, as interest |
| `SUPPLEMENTAL_REDUCTION` | Credit-support-capped subordinate reduction (CRT) |
| `MODIFICATION_LOSS` | A modification-loss priority that interleaves interest reductions with the write-down (CRT). An interest rung shares by class balance, or by accrued interest with `"shareBy": "INTEREST_ACCRUAL"` |
| `WRITEDOWN` | Loss allocation (reverse seniority); `size: "periodLoss"` (default) or `"overPool"` |
| `WRITEUP` | Writes earlier write-downs back up to the pool |
| `RESERVE_DEPOSIT` | Reserve account deposits |
| `EXCESS_TURBO` | Pays the notes principal out of excess interest, to an OC target or to the pool (`target: 0`) |
| `EXCESS_RELEASE` / `EXCESS` | Pays out the remaining excess (one step under two names) |
| `CAP_CARRYOVER` | Net WAC cap shortfall payback |

`executionOrder` lists which steps run and in what sequence. A name no step answers to is refused, not ignored. The default order is:

```
EXPENSE -> INTEREST -> PRINCIPAL_SCHEDULED -> PRINCIPAL_UNSCHEDULED -> PRINCIPAL_RECOVERY ->
[ACCRUAL] -> WRITEDOWN -> [RESERVE_DEPOSIT] -> EXCESS_TURBO -> EXCESS_RELEASE
```

`ACCRUAL` is in it when the deal carries an accrual class, `RESERVE_DEPOSIT` when the deal declares a deposit step.

### Payable structures

Each step uses a payable structure tree to define distribution order:

| Structure | DSL | Description |
|---|---|---|
| Single | `SINGLE('A')` | One class |
| Sequential | `SEQ(A, B, C)` | Pay A fully, then B, then C |
| Pro rata | `PRORATA(A, B)` | Split proportionally by balance |
| Fixed shares | `SPLIT('30,70', A, B)` | Each leg its stated % of the amount, whatever the balances; a retired leg's share goes to the rest (JSON: `{"type": "SPLIT", "shares": [30, 70], "children": [...]}`) |
| Proforma | `PROFORMA(A, 0.6, B, 0.4)` | `SPLIT` with its shares written as fractions |
| Shifting interest | `SHIFTI(0.7, seniors, subs)` | Split by percentage (70/30), constant or from a variable |
| Enhancement cap | `CSCAP(0.055, seniors, subs)` | Redirect excess credit support to subs |
| Target balance | `TARGET('var', primary, cap)` | Pay the primary leg down to a target balance, the rest to the cap leg |
| Planned amortization | `PAC('schedule', senior, support)` | Pay the PAC class to its scheduled balance, the rest to support |
| Segment | `SEGMENT('1', 6000000, order)` | A part of some classes' principal paid by name, down from its own balance; its payments go on by `order`, and segments whose payments are aggregated state the same one; a notional follows one by `"notionalReference": "SEGMENT_1"` (JSON: `{"type": "SEGMENT", "segment": "1", "segmentBalance": 6000000, "children": [...]}`) |
| Fixed amount | `FIXED(var, primary, overflow)` | Up to a dollar amount each payment date to primary, the rest to overflow, then back to primary. One amount per date across scheduled, prepaid and recovered principal; what a date does not pay is not carried forward. For an amount with a start date, give its scheduled variable a row of 0 up to that date: before its first row a scheduled variable reads the nearest row's value |
| Forced paydown | `FORCE_PAYDOWN(forced, support)` | Force one tranche to zero first |
| Accrete | `ACCRETE('OC')` | Accrete an OC class's balance from excess |

Structures can be nested: `SEQ(PRORATA('A-1','A-2','A-3'), SINGLE('B'), SINGLE('C'))`.

### Trigger-dependent structures

Principal structures can switch based on trigger pass/fail state:

```json
{
  "type": "PRINCIPAL",
  "source": "scheduled",
  "rules": [
    {
      "when": { "pass": ["CE_Test"] },
      "structure": { "type": "SHIFTI", "shiftVariable": "ShiftPct", ... }
    },
    {
      "structure": { "type": "SEQ", "tranches": ["A", "B", "C"] }
    }
  ]
}
```

Rules are evaluated in order; the first match wins. A rule with no `when` is the unconditional fallback. Triggers are formulas over the deal's state (delinquency, cumulative loss including modification write-downs, credit support, OC and dates); a termination trigger ends the deal, and can pay interest for the month of redemption. In a `ComposableStructure` deal, when every collateral group states a termination trigger of the same type for itself (all mandatory or all optional) and the groups share no class, each one ends its own group and the others run on; otherwise the first to fire ends the deal.

An `ACCRUAL` step takes `rules` too, in place of its `structure`, for an accrual amount whose order depends on a trigger. Every rule but the last states a `when`; the last states none and is paid when no other matches. State conditions that cannot be met together.

```json
{
  "type": "ACCRUAL",
  "tranche": "ZA",
  "rules": [
    { "when": { "pass": ["BelowSchedule"] }, "structure": { "type": "SEQ", "tranches": ["ZA"] } },
    { "structure": { "type": "SEQ", "tranches": ["VA", "ZA"] } }
  ]
}
```

### Deal-level features

These sit on `unifiedWaterfall`, on `deal`, or on the step named:

| Field | What it does |
|---|---|
| `waterfallOrder` | `standard` (all interest, then all principal), `interestFirst` or `principalFirst` (per seniority level) |
| `coverageCascade` | CLO OC/IC tests, each level curing by diverting interest to principal |
| `interestDiversion` | Reinvestment-period interest diversion test, run to a fixed point |
| `incentiveFee` | A fee on the residual above a hurdle IRR |
| `deferrableNotes` | Unpaid interest added to a deferrable class's balance while a senior class is outstanding |
| `expensesAfterInterest` / `expensesFromPrincipal` | Expenses carried past interest, topped up or paid from principal proceeds |
| `interestFromPrincipal` / `principalAfterNotes` | Notes' unpaid interest paid from principal ahead of their principal; principal left after the notes |
| `writeNotesDownToPool` | Write the notes down to the pool's balance |
| `lossesRealizedOnLiquidation` | Realize a loss when the loan is liquidated (after the recovery lag), not when it defaults |
| `computedVariables` | Named formulas the steps and triggers read |
| `deal.reinvestment` | Buy new collateral from templates during the reinvestment period, on the run's own assumptions |
| `deal.exchangeShares` | Exchangeable (MACR / MX) combinations of classes |
| `ocTarget` (on `EXCESS_TURBO`) | Target OC = max(percent × pool, floor), optionally with a yield supplement OC schedule (`ysoc`) |

### Collateral groups

A deal whose classes are each paid only from their own group's collateral (an agency REMIC's Security Groups) states each group past the first in `unifiedWaterfall.groups`, with its own steps; `steps` are group `"1"`'s:

```json
"unifiedWaterfall": {
  "executionOrder": ["INTEREST", "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY", "WRITEDOWN"],
  "steps": [ ...group 1's steps over A and B... ],
  "groups": [{ "groupNum": "2", "steps": [ ...group 2's steps over C and D... ] }]
}
```

A class is in the group whose steps name it, and is paid only from the collateral rows carrying that `groupNum`; a net-WAC class bears its own group's rate. Each group states `INTEREST`, `PRINCIPAL` (scheduled) and `WRITEDOWN`, and may state `ACCRUAL`, `PREPAYMENT_PENALTY` and `MODIFICATION_LOSS`; the `executionOrder` is one for every group. An exchange (MX) class is in its components' group; one exchanged for classes of more than one group, or for a shared class, is shared itself and is settled once a period, after every group has paid, from its components wherever they are. Its groups' own net WAC stands.

Two fields on a group cover a group that is not paid solely from its own collateral (a CMBS asset group, whose loan's principal pays its own class first and then the pooled cascade):

- `"sharesClasses": true` — its steps may name classes another group's steps name. A class two groups name is shared: every group holds it, each paying it from its own collateral, and it takes its place in group 1's loss order. Every group past the first that names a shared class states it.
- `"interest": "pooled"` — its collateral's interest (and net interest) is posted in group 1's row each period, so group 1's `INTEREST` step pays it; its own `INTEREST` step may then pay only classes group 1's also pays. `"own"`, the default, pays it through its own `INTEREST` step.

A loan-specific group (a note held outside the pool, paying only its own classes, an interest-only class with the classes it is notional to, a vertical interest pro rata beside them) needs neither: it is a group's steps over its own classes.

A group whose classes are paid from each of its subgroups' own principal (a `SUBGROUP_SPLIT`: "60% of the Subgroup 2A Principal Distribution Amount and 20% of Subgroup 2B's to C") states each asset's subgroup in the collateral request: `"groupNum": "2", "subgroup": "2A"`. `/api/CalcCollateral` projects each subgroup on its own and returns its rows as group `"2"`'s, each stating its `subgroup`, which is what `/api/Waterfall` reads; post them unchanged. Two groups may each have a subgroup of the same name (a deal's `"2A"` and the `"2A"` of a deal it holds, whose loans are posted under a group of their own); a subgroup is named apart from every group number of the request. A `notionalReference` on a subgroup (`"SUBGROUP_2A"`) may name another group's, and an exchange class of several groups' classes may follow any of their subgroups.

A `couponFormula` reads a subgroup's net WAC with `SUBGROUP_NET_WAC('1A')` ("the lesser of 3.50% and the Subgroup 1A WACR" is `MIN(3.5, SUBGROUP_NET_WAC('1A'))`), and several subgroups' together, weighted by their balances at the start of the period, with `SUBGROUP_NET_WAC('5Q,5R')`. `SUBGROUP_BEGIN_BALANCE('1B')` is that opening balance, for a rate struck on a subgroup's share (a pool's WACR with Subgroup 1B's rate "assumed to be 3.60%"). Like `group_net_wac`, the net WAC is the period's net interest over its opening balance. The subgroup may be another group's. It is 0 once the named subgroups have paid off; a subgroup the collateral does not state is refused, and so are interest-only holdings (`notional` rows) named with collateral that has principal.

Refused: a class two groups' steps name unless the groups past the first state `sharesClasses`, a pooled group whose `INTEREST` step pays a class group 1's does not, an `interest` other than `own` or `pooled`, a group numbered other than 2, 3, ..., a group stated twice, any other step type in a group, explicit `dealStructures` beside the groups, an engine other than ComposableStructure, and collateral whose groups are not exactly the waterfall's (a group with steps and no collateral, or collateral no group's steps pay).

A group whose classes are all interest-only (a group holding only IO strips) is paid like any other: its classes' notional follows its collateral's balance.

#### Groups that start in different months

Some deals pay one group's classes first a month after the rest ("beginning in June 2026 or, solely with respect to a Group 1 Class, July 2026"). `deal.groupFirstPayDates` states each group's own first Payment Date, for every group the collateral carries:

```json
"deal": {
  "groupFirstPayDates": { "1": "2026-07-15", "2": "2026-06-15" },
  ...
}
```

Post every group's collateral as it is projected, from the same month. By default (`firstPeriodCollateralPolicy` `Align`) a group's first collateral month funds its own first Payment Date and each later month the next one, so group 1 above pays May's collections in July while group 2 pays them in June; group 1's classes have no row in June. Under `Align` a later group's classes accrue at most one month to their first Payment Date, however far back the closing date is. `Fold` and `Drop` apply up to the group's own first month. Only collateral dated before a group's first month is moved, so on a seasoned run, projected from a later month, every group pays the rows as they are dated.

A class states a `firstPayDate` in its group's month, or none and takes its group's. The payment delay a class is priced at stays the caller's: a class paid on the 15th for the second preceding month is priced with `payDelay: 44`, not 14. Payment dates, scheduled variables, triggers and WALs all read the group's own dates. Without the field every group starts on the deal's date, as before.

Refused: a group of the collateral left out, or one it does not carry; a class whose `firstPayDate` is in another month than its group's; a class shared by, exchanged from, or notional to groups that start in different months; pooled interest between them; a deal that does not pay monthly, reinvests, or states `collateralAccrualStartDate`; an underlying deal that states the field; and a deal terminated before one of its groups starts.

### Groups backed by other deals (nested waterfalls)

A group whose Trust Assets are classes of another deal (an agency re-REMIC's Underlying Certificates) states that deal under `underlying`, on the group (`groups[n].underlying`) or, for group 1, on the waterfall (`unifiedWaterfall.underlying`):

```json
"groups": [{
  "groupNum": "2",
  "steps": [ ...group 2's steps over its own classes... ],
  "underlying": [{
    "deal": { "dealName": "CHILD", "tranches": [...], "exchangeShares": [...], "unifiedWaterfall": {...} },
    "collateralGroup": "2:CHILD",
    "currentBalances": { "AC": 42000000, "BK": 10000000 },
    "holdings": [{ "class": "BC", "fraction": 1.0 }]
  }]
}]
```

- The child deal is whole: its own tranches, waterfall and exchange shares. Its loans are rows of the same request's `collateralCashflows`, projected in the same `/api/calccollateral` call and on the same assumptions as the parent's, and tagged with a group number of their own (`collateralGroup`; a child of several groups states `collateralGroups`, each of its group numbers to the tag its rows carry). A child's group that itself holds another deal needs no tag, unless it has loans of its own as well.
- `currentBalances` sets each child class's balance at the projection date, in dollars; a class not named keeps its tranche's factor.
- The engine runs the child's waterfall on its rows, then mints the group's collateral rows from the held `fraction` of each held class, month by month: scheduled and unscheduled principal, interest (as interest and net interest), begin and end balance and prepayment penalties. The group's rate is the period's interest over its begin balance, so a net-WAC class bears the held class's rate. An interest-only holding passes up its interest on the held fraction of its notional, and no principal; held beside a principal class, it adds its interest to the group and no balance, so the group's rate is all of that interest over the principal classes' balance. An exchange (MX) class is held like any other class.
- The group is then paid by its own steps, as if those rows had been posted to it.
- A child's classes may pay a month or more after the collateral month they distribute: by default the engine moves each collateral month before a deal's first pay date onto the next pay date in turn, so a pool projected from the month before the first distribution pays each month's collections the month after. The engine reads that lag from the child's run (its first distribution month less its first collateral month, which must hold for every distribution) and mints the group's row for each collateral month from the child's distribution of it, dated as that collateral month. The parent's own groups follow the same convention, so the parent pays each held class's cash in the month the child pays it.
- A group may have loans of its own and hold underlying classes (a Trust Asset Group of pools and Underlying Certificates): its collateral each month is its own row plus the held classes' cash, balances, principal, interest, net interest and penalties added and the rates weighted by begin balance. Its other fields (defaults, losses, fees) are its loans' alone, and `groupCollateral` reports the holdings' share alone.
- A child may hold other deals in turn, so the request's deal heads a tree. The whole tree is checked before any waterfall runs. The depth has no model limit; a safety ceiling refuses a chain more than 32 trusts below the top deal, by name.
- Each deal in the tree is run once, however many groups hold it and at whatever depth (a diamond: two groups, or two deals, holding classes of the same deal), and every holder reads that one run. A deal held in two places must be stated identically in both.
- A deal held in several places can be stated once, in the request's `underlyingDeals` (the deal with its `collateralGroup(s)` and `currentBalances`, no holdings), and held by name: `{ "dealName": "CHILD", "holdings": [...] }`. Stated inline, a shared deal is repeated under every holder, so a tree with much sharing grows the request with the paths to each deal; held by name, it grows with the distinct deals.
- The response's `underlyingCashflows` lists every holding in the tree, top down: the `holder` deal, its `groupNum`, the child's `dealName`, the holdings and the rows the group was paid from (`groupCollateral`). `underlyingDeals` reports each deal in the tree once, by name: every class as its waterfall paid it, and its summary. A deal with no `underlying` is run exactly as before and reports neither.
- Cost is linear in the distinct deals: about 8 ms and 8.5 MB allocated per 360-period, one-group deal, measured on chains up to 32 trusts deep and on a tree of 65 deals in which every deal is held by two others.

Refused: a deal that holds itself through any path; a chain more than 32 trusts deep; a deal held in two places and stated differently; a child with no name or classes; a holding by name of a deal `underlyingDeals` does not state, or one that also states the deal, its tag or its current balances; an `underlyingDeals` entry stated twice, stating a holding, or that no group holds; a held class or a current balance for a class the child does not state; a fraction outside (0, 1]; a class held twice; a row group claimed by two deals' loans, or one that is one of the own groups of a deal above it; a child whose loan-paid groups' rows are not all stated, or not in the collateral; a group with loans of its own whose rows pay on another day of the month than its holdings, or that holds interest-only classes; a group holding both interest-only and principal classes whose interest-only class is still paid after its principal classes retire; a child that distributes on two dates in one month, whose classes do not pay a fixed number of months after the collateral they distribute (a child paying other than monthly is not modelled yet), or whose held class misses a distribution before its last; a written-down held class; and any refusal of the child's own, under the parent's name.

### Prepayment penalties

An asset may state a prepayment penalty schedule, `prepaymentPenalties`: steps of `{ "from", "pct" }` in date order. From the payment date in `from`'s month, a voluntary prepayment pays `pct` percent of the principal prepaid, until the next step; the last step is a 0 where the penalty ends. Defaults, balloons and the end of the projection pay none. The schedule does not hold prepayments (call protection is `lockoutEndDate` and its siblings). The response lists the assets whose schedule ran in `prepaymentPenaltyAssetIds`, and each period's `prepaymentPenalty` is its own field, not part of `interest`.

A deal pays the penalties with a `PREPAYMENT_PENALTY` step after `INTEREST`, naming the classes and their shares (totalling 100):

```json
{ "type": "PREPAYMENT_PENALTY", "shares": [{ "tranche": "IO", "pct": 100 }] }
```

A share can also follow class balances, end after a number of dates, or take what the others leave:

```json
{ "type": "PREPAYMENT_PENALTY", "shares": [
  { "tranche": "AJ", "throughPeriod": 60,
    "ratio": { "multiplierPct": 60, "classes": ["AC", "AD", "AJ"], "balances": "after" } },
  { "tranche": "IO", "remaining": true }
] }
```

- `ratio` pays `multiplierPct` percent (it may be over 100) x the class's balance / the sum of the balances of `classes`, which include the class. `balances` is `"before"` or `"after"` the date's payments, and has no default. After means after every step and any redemption on that date, wherever the step is in the order. A retired class is paid nothing. `"principal"` takes the ratio of the principal the date pays the classes, in place of their balances ("a fraction, the numerator of which is the Principal Distribution Amount allocated to Class AJ for the related Distribution Date"); an Accrual Amount paid as principal is in it.
- `ratio.of` names the classes of the numerator when they are not the paid class: `{ "tranche": "XA", "ratio": { "multiplierPct": 100, "of": ["BA"], "classes": ["BA", "C", "Z"], "balances": "before" } }` pays the interest-only class XA by BA's balance. Each of them is among `classes`.
- `throughPeriod` is the last Distribution Date the share is paid on, counted by month from the class's `firstPayDate` (period 1); absent, there is no limit. A fixed `pct` can state it too.
- `pct` beside a `remaining` class is paid only while its class is outstanding: on each date the class opens with a balance, the date it retires on included. After that its part goes to the `remaining` class. This does not apply to a class with no principal balance of its own, such as an interest-only class. With no `remaining` class, a `pct` share is paid whether or not its class is retired.
- `remaining` takes whatever is left, and is needed by any `ratio` or `throughPeriod`, unless the shares always total 100 by themselves: ratios of one percent over one denominator whose numerators are, between them, its every class once are together that percent (on balances before payments or on principal, not on balances after), and those percents and the fixed shares total 100. A penalty collected when none of the classes is outstanding, or is paid principal, is refused. The other shares then need not total 100. If they come to more than the penalties (a multiplier over 100 can do this), they are paid in the order stated until the penalties run out, and the `remaining` class gets nothing. That order is this engine's rule: the offering documents reviewed do not address the case. The total paid is always the penalties collected.

- `subgroup` makes the share one of that subgroup's penalties: `{ "tranche": "AI", "pct": 100, "subgroup": "1A" }, { "tranche": "BI", "pct": 100, "subgroup": "1B" }` pays each interest-only class the penalties its own Trust Assets collect. It takes collateral stated by subgroup. Every share states one, or none does; each subgroup's shares follow the rules above by themselves, so a class may be named once in each. A subgroup the collateral does not state, and penalties collected by a subgroup no share names, are refused.

Refused, with the class named: a share stating more than one of `pct`, `ratio` and `remaining`; a ratio or dated share with no `remaining` class, or two of them; fixed shares over 100 in total; a `remaining` share with a `throughPeriod`; a `throughPeriod` under 1, or on a class with no `firstPayDate`; and a ratio with no positive multiplier, no `balances`, an unknown field, or `classes` that leave out the paid class (or one of `of`), repeat one, or name one that has no principal balance of its own or is paid by several collateral groups.

An exchange (MX) class is passed its components' penalties as it is their interest: by coupon, when it states one. A document can state otherwise ("allocated concurrently to MX Classes AH and AJ, pro rata based on their then current outstanding Class Principal Balance", which leaves out their interest-only sibling). `exchangeShares[].prepaymentPenalties` states it, for a class exchanged for one other: `"byBalance"` passes on all the penalties of the part exchanged, whatever the coupon, and `"none"` passes on none. `"byBalance"` needs a class of principal and interest with the same original balance as that part; any other value, or either on a class exchanged for several, is refused.

Each class is paid its share whole, as interest: it is in the class's `interest` and also reported as its `prepaymentPenalty`. A penalty no step pays, a step with no shares, shares that do not total 100 with no `remaining` class, a class the deal does not carry, and a step ahead of `INTEREST` are refused.

### Excess spread covering losses

How excess spread meets losses is stated in two step fields, neither on unless stated: `EXCESS_TURBO` with `target: 0` pays the notes down to the pool out of excess interest, and `WRITEDOWN` with `size: "overPool"` writes down only what the notes still stand above the pool. A deal that states either is checked for its execution order, its shape, and what the two steps find as they run, because a mis-stated deal would otherwise return a plausible grid with a loss counted wrongly. See [docs/excess-spread-losses.md](docs/excess-spread-losses.md).

## Revolving trusts

`POST /api/revolving` runs N series over one pool. A request names the `program`, the `statementDate` (the month end of the last closed period), the `poolBalance`, the forecast `drivers` (payment rate, new receivables, yield, charge-offs, recoveries, dilution), and its `series`, each with its classes, fees, phase dates (`accumulationStart`, `expectedDate`, a `controlledAmount`), principal and excess sharing, and required reserve. `actualPeriods` replays printed monthly pool figures first and forecasts on from the last one.

`program.ownerTrust` runs an amortizing owner trust over an installment pool, and `program.masterTrust` a master trust of series valued at their own discount rates over one installment pool. `POST /api/revolving/pool` runs an installment pool on its own.

## Project structure

```
src/
  GraamFlows.Api/          REST API (ASP.NET Core): controllers, request models, transformers
  GraamFlows.Cli/          Command-line interface (run, wal-tests, run files)
  GraamFlows.Core/         Collateral, waterfall, revolving and rules engines; triggers
  GraamFlows.Domain/       Domain models (Deal, Tranche, PayRule, etc.)
  GraamFlows.Objects/      Interfaces, enums, data contracts
  GraamFlows.Util/         Pricing analytics, calendars, day counters, term structure, solvers
tests/
  GraamFlows.Tests/        Unit and integration tests (xUnit)
samples/                   Example deal models
docs/                      Reference for the cash ledger and the excess-spread loss checks
```

### Core components

- **Amortizer** (`Core/AssetCashflowEngine/Amortizer.cs`) — High-performance collateral cashflow generator. Uses a struct-of-arrays asset layout (`AssetDataArrays`) and tight, allocation-free inner loops for cache locality — execution itself is single-threaded. Projects scheduled principal, prepayments, defaults, recoveries, delinquencies and prepayment penalties.
- **ComposableStructure** (`Core/Waterfall/Structures/ComposableStructure.cs`) — The waterfall execution engine. Runs step-based waterfall periods, tracking available funds through each step; each principal payment returns a receipt of what it paid, and the step spends that.
- **Payable structures** (`Core/Waterfall/Structures/PayableStructures/`) — Composable payment distribution trees (Sequential, Prorata, Split, ShiftingInterest, EnhancementCap, Target, PAC, etc.).
- **RulesEngine** (`Core/RulesEngine/`) — Compiles PayRule DSL formulas into executable C# at runtime using Roslyn. Supports trigger conditions, variable lookups, balance queries, and structure-building functions. Identical rules compile once.
- **Revolving engine** (`Core/Revolving/`) — Pool ledger, allocator, series phases, funding accounts and triggers for revolving trusts; installment pools, owner trusts and master trusts.
- **UnifiedWaterfallBuilder** (`Api/Transformers/UnifiedWaterfallBuilder.cs`) — Transforms the steps-based JSON format into PayRule DSL for the engine. The other mappers in `Api/Transformers/` turn the deal-level features (coverage cascade, interest diversion, incentive fee, reinvestment, YSOC, revolving programs) into engine objects.
- **Cashflow** (`Util/Finance/Cashflow.cs`) — Bond analytics calculator. Computes price, yield, Z-spread, discount margin, modified duration, WAL, and accrued interest from any cashflow stream against a term structure.
- **Solvers** (`Util/Solvers1D/`) — Numerical root-finding (Brent, Newton-Raphson, bisection, etc.) used by the pricing engine to solve for yield and spread.

## License

[Business Source License 1.1](LICENSE). You may use the engine at no charge, including inside your own firm. You may not sell access to it as a service that runs structured credit cashflow projections, waterfalls or bond analytics for others. It converts to Apache 2.0 on April 3, 2029. For other arrangements write to licensing@graam.ai.

Parts of the engine are based on other open-source work: QLNet, QuantLib and Ryan Seghers' cubic spline code. Their licenses and the files concerned are in [THIRD_PARTY_NOTICES](THIRD_PARTY_NOTICES).
