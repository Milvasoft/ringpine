import { Lanes } from '../chart'
import { num, t, tf, unit, type Key } from '../i18n'
import { Field, Segments, Select } from '../ui'
import { dur } from '../units'
import { NumField } from './Places'

export interface AnomalySetting { sensitivity: string; direction: string; minCount: number }
export interface AnomalySeen { step: number; times: number; days: number; learning: boolean; points: { t: string; v: number | null; usual: number | null; high: number | null; low: number | null; fired: boolean }[] }
export const ANOMALY: AnomalySetting = { sensitivity: 'medium', direction: 'up', minCount: 20 }
export const ANOMALY_MINUTES = [5, 10, 15, 30, 60, 120, 180, 360]

/** Uyarı kuralı formunun "olağan dışı" türüne özgü bölümü. */
export function AnomalyFields({ a, set, duration, onDuration, agg, onAgg }: { a: AnomalySetting; set: (x: Partial<AnomalySetting>) => void; duration: boolean; onDuration: (v: boolean) => void; agg: string; onAgg: (v: string) => void }) {
  return <>
    <div className="field"><div className="label">{t('anomalyWhat')}</div><Segments label={t('anomalyWhat')} tour="rule-anomaly-what" value={duration ? 'duration' : 'count'} onChange={(x) => onDuration(x === 'duration')} items={[{ id: 'count', label: t('anomalyCount') }, { id: 'duration', label: t('duration') }]} /></div>
    {duration && <Field label={t('calculation')}>{(id) => <Select id={id} label={t('calculation')} tour="rule-anomaly-agg" width="100%" value={agg} onChange={onAgg} options={['p50', 'p95', 'p99'].map((x) => ({ value: x, label: t(`agg.${x}` as Key) }))} />}</Field>}
    <div className="pair even">
      <Field label={t('anomalySensitivity')} tip={t('anomalySensitivityTip')}>{(id) => <Select id={id} label={t('anomalySensitivity')} tour="rule-anomaly-sensitivity" width="100%" value={a.sensitivity} onChange={(sensitivity) => set({ sensitivity })} options={['low', 'medium', 'high'].map((x) => ({ value: x, label: t(`anomaly.${x}` as Key) }))} />}</Field>
      <Field label={t('anomalyDirection')}>{(id) => <Select id={id} label={t('anomalyDirection')} tour="rule-anomaly-direction" width="100%" value={a.direction} onChange={(direction) => set({ direction })} options={['up', 'down', 'both'].map((x) => ({ value: x, label: t(`anomaly.${x}` as Key) }))} />}</Field>
    </div>
    <NumField label={t('anomalyMin')} tip={t('anomalyMinTip')} tour="rule-anomaly-min" value={String(a.minCount)} onChange={(x) => set({ minCount: Number(x) })} />
  </>
}

/** Kural geçen hafta açık olsaydı ne zaman uyarırdı? */
export function AnomalyPreview({ d, duration }: { d: AnomalySeen; duration: boolean }) {
  if (d.learning) return <p className="note" role="status">{t('anomalyLearning')}</p>
  const v = (k: 'v' | 'usual' | 'high' | 'low') => d.points.map((p) => p[k] ?? NaN), has = (k: 'high' | 'low') => d.points.some((p) => p[k] !== null), limit = [...(has('high') ? [{ key: 'high', name: t('anomalyHigh'), color: 'var(--other)', values: v('high') }] : []), ...(has('low') ? [{ key: 'low', name: t('anomalyLow'), color: 'var(--other)', values: v('low') }] : [])]
  const key = (color: string, name: string) => <span><i className="dot" style={{ background: color }} />{name}</span>
  return (
    <div className="stack" style={{ gap: 8 }}>
      <p role="status">{d.times ? tf('anomalyTimes', { n: num(d.times), d: unit(d.days, 'day') }) : tf('anomalyNever', { d: unit(d.days, 'day') })}</p>
      <Lanes times={d.points.map((p) => Date.parse(p.t))} step={d.step} lanes={[
        { key: 'v', kind: 'lines', height: 130, fmt: duration ? dur : num, series: [...limit, { key: 'usual', name: t('anomalyUsual'), color: 'var(--quiet)', values: v('usual') }, { key: 'v', name: t('anomalyValue'), color: 'var(--c1)', values: v('v') }] },
        ...(d.times ? [{ key: 'fired', kind: 'bars' as const, height: 14, fmt: (x: number) => (x ? t('anomalyFired') : ''), series: [{ key: 'fired', name: t('firing'), color: 'var(--warn-fill)', values: d.points.map((p) => (p.fired ? 1 : 0)) }] }] : []),
      ]} legend={<>{key('var(--c1)', t('anomalyValue'))}{key('var(--quiet)', t('anomalyUsual'))}{key('var(--other)', t('anomalyLimit'))}{d.times > 0 && key('var(--warn-fill)', t('anomalyFired'))}</>} />
    </div>
  )
}
