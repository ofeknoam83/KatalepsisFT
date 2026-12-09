// Copied from Katalepsis Rest/ClientApp/src/app/ria/shared/ria-definition.ts at commit 9847e4f.
import { IndexRules, ModelDefinition, OptionSleeve, PerpSleeve } from '../models/ria.models';
import { pct, usdCompact, words } from './ria-format';

export interface DefinitionSection {
  title: string;
  rows: { label: string; value: string }[];
  /** Tickers with a weight, shown as tags ("BTC 50%"). */
  weights?: { asset: string; weight: number }[];
}

const RULE_NAMES: Record<string, string> = {
  static: 'Static weights, rebalanced back to target',
  threshold: 'Static weights, rebalanced only when drift leaves the band',
  vol_target:
    'Volatility targeting: risk assets are scaled to a target volatility, the rest is cash',
  trend_ma: 'Trend filter: invested while the fast average is above the slow one, otherwise cash',
  dual_momentum: 'Dual momentum: the strongest assets with a positive return, otherwise cash',
  risk_parity: 'Risk parity: inverse-volatility weights',
  min_variance: 'Minimum variance: weights that minimise portfolio volatility',
  index: 'Rules-based index from a market-cap ranking',
  overlay: 'Overlay: the base model targets plus a derivatives sleeve',
};

const PARAMETER_NAMES: Record<string, string> = {
  targetVol: 'Target volatility',
  window: 'Window (days)',
  lookback: 'Lookback (days)',
  topN: 'Top N assets',
  slot: 'Weight per selected asset',
  fast: 'Fast average (days)',
  slow: 'Slow average (days)',
  riskyWeight: 'Weight in risk assets',
  cap: 'Cap per asset',
};

const PERP_MODES: Record<string, string> = {
  basis: 'Basis: short perp against the spot position to earn funding',
  trend_hedge: 'Trend hedge: short perp when the trend turns down',
  drawdown_hedge: 'Drawdown hedge: short perp after a drawdown trigger',
  funding_overlay: 'Funding overlay: hedge when funding is rich',
};

const OPTION_STRATEGIES: Record<string, string> = {
  covered_call: 'Covered call: sell calls against the spot position',
  collar: 'Collar: long put funded by a short call',
  buffer: 'Buffer: put spread with a short call from the premium',
  cash_secured_put: 'Cash-secured put: sell puts backed by cash',
  tail_hedge: 'Tail hedge: small yearly budget in far out-of-the-money puts',
};

function parameterValue(key: string, value: number): string {
  const fractional: boolean = Math.abs(value) > 0 && Math.abs(value) < 1;
  if (key === 'slot' || key === 'cap' || key === 'riskyWeight' || key === 'targetVol') {
    return pct(value, 0);
  }
  return fractional ? String(value) : value.toString();
}

function indexSection(index: IndexRules): DefinitionSection {
  const rows: { label: string; value: string }[] = [
    { label: 'Constituents', value: String(index.count) },
    { label: 'Weighting', value: words(index.weighting.replace('_', ' ')) },
    { label: 'Cap per constituent', value: pct(index.capWeight, 0) },
    { label: 'Rank buffer', value: `${index.bufferRanks} ranks` },
    {
      label: 'Min daily volume',
      value: usdCompact(index.minAverageDailyVolumeUsd),
    },
    { label: 'Reconstitution', value: words(index.reconstitution) },
  ];
  if (index.include.length) {
    rows.push({ label: 'Only', value: index.include.join(', ') });
  }
  if (index.exclude.length) {
    rows.push({ label: 'Excluded', value: index.exclude.join(', ') });
  }
  if (index.excludeCategories.length) {
    rows.push({
      label: 'Excluded categories',
      value: index.excludeCategories.join(', '),
    });
  }
  if (index.cashWeight > 0) {
    rows.push({ label: 'Cash', value: pct(index.cashWeight, 0) });
  }
  return { title: 'Index rules', rows };
}

function perpSection(perp: PerpSleeve): DefinitionSection {
  const rows: { label: string; value: string }[] = [
    { label: 'Mode', value: PERP_MODES[perp.mode] ?? words(perp.mode) },
    { label: 'Assets', value: perp.assets.join(', ') || 'Same as spot' },
    { label: 'Hedge ratio', value: pct(perp.hedgeRatio, 0) },
    { label: 'Max gross per asset', value: `${perp.maxGrossPerAsset}x` },
    { label: 'Min margin headroom', value: pct(perp.minMarginHeadroom, 0) },
  ];
  for (const [key, value] of Object.entries(perp.parameters ?? {})) {
    rows.push({
      label: PARAMETER_NAMES[key] ?? words(key),
      value: String(value),
    });
  }
  return { title: 'Perpetual sleeve', rows };
}

function optionSection(options: OptionSleeve): DefinitionSection {
  const rows: { label: string; value: string }[] = [
    {
      label: 'Strategy',
      value: OPTION_STRATEGIES[options.strategy] ?? words(options.strategy),
    },
    { label: 'Underlying', value: options.underlying },
    { label: 'Tenor', value: `${options.tenorDays} days` },
    {
      label: 'Roll',
      value: `${options.rollDaysBeforeExpiry} days before expiry`,
    },
    { label: 'Coverage', value: pct(options.coverage, 0) },
    { label: 'Settlement', value: words(options.settlement) },
  ];
  if (options.callMoneyness) {
    rows.push({
      label: 'Call strike',
      value: `${pct(options.callMoneyness, 0)} of spot`,
    });
  }
  if (options.putMoneyness) {
    rows.push({
      label: 'Put strike',
      value: `${pct(options.putMoneyness, 0)} of spot`,
    });
  }
  if (options.callDelta) {
    rows.push({ label: 'Call delta', value: String(options.callDelta) });
  }
  if (options.putDelta) {
    rows.push({ label: 'Put delta', value: String(options.putDelta) });
  }
  if (options.bufferFloorMoneyness) {
    rows.push({
      label: 'Buffer floor',
      value: `${pct(options.bufferFloorMoneyness, 0)} of spot`,
    });
  }
  if (options.budgetPerYear) {
    rows.push({
      label: 'Premium budget',
      value: `${pct(options.budgetPerYear, 1)} of NAV per year`,
    });
  }
  return { title: 'Options sleeve', rows };
}

/** Turns a model definition into readable sections: weights, rule, universe, sleeves, rebalance policy. */
export function describeDefinition(def: ModelDefinition): DefinitionSection[] {
  const sections: DefinitionSection[] = [];

  const rule: DefinitionSection = {
    title: 'Rule',
    rows: [{ label: 'Method', value: RULE_NAMES[def.rule] ?? words(def.rule) }],
  };
  if (def.baseModelCode) {
    rule.rows.push({ label: 'Base model', value: def.baseModelCode });
  }
  if (def.universe?.length) {
    rule.rows.push({ label: 'Universe', value: def.universe.join(', ') });
  }
  for (const [key, value] of Object.entries(def.parameters ?? {})) {
    rule.rows.push({
      label: PARAMETER_NAMES[key] ?? words(key),
      value: parameterValue(key, value),
    });
  }
  sections.push(rule);

  const weights: { asset: string; weight: number }[] = Object.entries(def.weights ?? {})
    .map(([asset, weight]) => ({ asset, weight }))
    .sort((a, b) => b.weight - a.weight);
  if (weights.length) {
    sections.push({
      title: 'Target weights',
      rows: [{ label: 'Cash asset', value: def.cashAsset }],
      weights,
    });
  }
  if (def.index) {
    sections.push(indexSection(def.index));
  }
  if (def.perp) {
    sections.push(perpSection(def.perp));
  }
  if (def.options) {
    sections.push(optionSection(def.options));
  }
  if (def.rebalance) {
    sections.push({
      title: 'Rebalancing',
      rows: [
        { label: 'Calendar', value: words(def.rebalance.calendar) },
        {
          label: 'Tolerance band',
          value: `±${(def.rebalance.band * 100).toFixed(1)} pp`,
        },
        { label: 'Min trade', value: usdCompact(def.rebalance.minTradeUsd) },
        {
          label: 'Execution window',
          value: `TWAP ${def.rebalance.twapMinutes} min`,
        },
        {
          label: 'Max weight per asset',
          value: pct(def.constraints?.maxWeightPerAsset ?? 1, 0),
        },
      ],
    });
  }
  return sections;
}
