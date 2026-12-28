import { getRecurringScheduleOptions, getScheduleOptions } from '@/domain/schedules'
import { getOccurrences } from '@/domain/schedules/utils'
import { describe, expect, it } from 'vitest'

const day = (value: string) => new Date(`${value}T00:00:00.000Z`)
const days = (type: string, data: Record<string, unknown>, start: string, end: string) =>
  getOccurrences(type, data, day(start), day(end)).map((date) => date.toISOString().slice(0, 10))

describe('getOccurrences', () => {
  it.each<[string, Record<string, unknown>, string, string, string[]]>([
    ['every_budget', {}, '2026-12-17', '2026-12-30', ['2026-12-17']],
    [
      'weekly',
      { dayOfWeek: '5' },
      '2027-01-01',
      '2027-01-15',
      ['2027-01-01', '2027-01-08', '2027-01-15'],
    ],
    [
      'biweekly',
      { anchorDate: '2026-12-17' },
      '2026-12-01',
      '2026-12-31',
      ['2026-12-03', '2026-12-17', '2026-12-31'],
    ],
    // The date counts, whatever day of the week an older record holds
    [
      'biweekly',
      { anchorDate: '2026-12-18', dayOfWeek: '4' },
      '2026-12-17',
      '2026-12-31',
      ['2026-12-18'],
    ],
    ['monthly', { dayOfMonth: '30' }, '2027-02-01', '2027-03-31', ['2027-02-28', '2027-03-30']],
    ['monthly', { dayOfMonth: 'last' }, '2027-02-01', '2027-03-31', ['2027-02-28', '2027-03-31']],
    ['bimonthly_1_15', {}, '2027-01-01', '2027-01-31', ['2027-01-01', '2027-01-15']],
    ['bimonthly_15_last', {}, '2027-01-01', '2027-01-31', ['2027-01-15', '2027-01-31']],
    [
      'quarterly',
      { anchorDate: '2026-11-30' },
      '2026-01-01',
      '2026-12-31',
      ['2026-02-28', '2026-05-30', '2026-08-30', '2026-11-30'],
    ],
    [
      'semiannually',
      { anchorDate: '2026-05-01' },
      '2027-01-01',
      '2027-12-31',
      ['2027-05-01', '2027-11-01'],
    ],
    [
      'annually',
      { month: '2', dayOfMonth: '29' },
      '2027-01-01',
      '2028-12-31',
      ['2027-02-28', '2028-02-29'],
    ],
    ['biweekly', {}, '2027-01-01', '2027-01-31', []],
  ])('%s %o', (type, data, start, end, expected) => {
    expect(days(type, data, start, end)).toEqual(expected)
  })

  it('knows every schedule recurring items offer', () => {
    const data = { anchorDate: '2027-01-05', dayOfWeek: '2', dayOfMonth: '5', month: '1' }
    for (const { value } of getRecurringScheduleOptions()) {
      expect(days(value, data, '2027-01-01', '2027-12-31'), value).not.toEqual([])
    }
  })

  it('does not let budgets follow budgets', () => {
    expect(getScheduleOptions().map(({ value }) => value as string)).not.toContain('every_budget')
  })
})
