import { t } from '../i18n'
import { qs, useApi, useProjects } from '../lib'
import { Field, Select } from '../ui'

/** Son bir haftada log gelen servis ve ortamlar. Listede olmayan da yazılabilir; yeni servis henüz log göndermemiş olabilir. */
export function usePlaces(project?: string | null) {
  const r = useApi<{ service: string; env: string }[]>('/services' + qs({ from: '7d', project })), of = (k: 'service' | 'env') => [...new Set((r.data ?? []).map((x) => x[k]))].filter(Boolean).sort()
  return { services: of('service'), envs: of('env') }
}
const opts = (list: string[], now: string, all: string) => [{ value: '', label: all }, ...[...new Set([...list, now])].filter(Boolean).map((x) => ({ value: x, label: x }))]
export const ServiceField = ({ list, value, onChange, tour, tip }: { list: string[]; value: string; onChange: (v: string) => void; tour?: string; tip?: string }) => <Field label={t('service')} tip={tip}>{(id) => <Select id={id} free label={t('service')} tour={tour} width="100%" value={value} onChange={onChange} options={opts(list, value, t('allServices'))} />}</Field>
export const EnvField = ({ list, value, onChange, tour }: { list: string[]; value: string; onChange: (v: string) => void; tour?: string }) => <Field label={t('env')}>{(id) => <Select id={id} free label={t('env')} tour={tour} width="100%" value={value} onChange={onChange} options={opts(list, value, t('allEnvs'))} />}</Field>
/** Tek proje varken hiç görünmez. `all` verilmezse bir proje seçmek gerekir. */
export function ProjectField({ value, onChange, tour, tip, all = true }: { value: string; onChange: (v: string) => void; tour?: string; tip?: string; all?: boolean }) {
  const { all: list, many } = useProjects()
  if (!many && (!value || value === 'default')) return null
  return <Field label={t('project')} tip={tip}>{(id) => <Select id={id} label={t('project')} tour={tour} width="100%" value={value} onChange={onChange} options={[...(all ? [{ value: '', label: t('allProjects') }] : []), ...list.map((p) => ({ value: p.id, label: p.name }))]} />}</Field>
}
/** Tam sayı alanı: rakam dışını kabul etmez, tarayıcının ok düğmelerini göstermez. */
export const NumField = ({ label, tip, value, onChange, tour, unit, error }: { label: string; tip?: string; value: string; onChange: (v: string) => void; tour?: string; unit?: string; error?: string }) => <Field label={label} tip={tip} error={error}>{(id) => <div className="unitbox"><input id={id} className="input" data-tour={tour} autoComplete="off" inputMode="numeric" value={value} onChange={(e) => onChange(e.target.value.replace(/\D/g, '').slice(0, 9))} />{unit && <span className="faint" aria-hidden="true">{unit}</span>}</div>}</Field>
