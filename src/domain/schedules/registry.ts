/**
 * Schedule Registry
 *
 * This is the single source of truth for all supported schedule types.
 * Each schedule defines what fields it needs (shown conditionally in the UI).
 * getOccurrences in utils.ts works out the days each one falls on.
 */

import type { Field } from 'payload'
import type { DatedScheduleType, ScheduleDefinition, ScheduleType } from '@/domain/schedules/types'

// Reusable option constants - exported for use in index.ts
export const DAYS_OF_WEEK_OPTIONS = [
  { label: 'Sunday', value: '0' },
  { label: 'Monday', value: '1' },
  { label: 'Tuesday', value: '2' },
  { label: 'Wednesday', value: '3' },
  { label: 'Thursday', value: '4' },
  { label: 'Friday', value: '5' },
  { label: 'Saturday', value: '6' },
]

export const MONTHS_OPTIONS = [
  { label: 'January', value: '1' },
  { label: 'February', value: '2' },
  { label: 'March', value: '3' },
  { label: 'April', value: '4' },
  { label: 'May', value: '5' },
  { label: 'June', value: '6' },
  { label: 'July', value: '7' },
  { label: 'August', value: '8' },
  { label: 'September', value: '9' },
  { label: 'October', value: '10' },
  { label: 'November', value: '11' },
  { label: 'December', value: '12' },
]

export const DAYS_OF_MONTH_OPTIONS = [
  ...Array.from({ length: 30 }, (_, i) => ({
    label: `${i + 1}${i === 0 ? 'st' : i === 1 ? 'nd' : i === 2 ? 'rd' : 'th'}`,
    value: `${i + 1}`,
  })),
  { label: '31st or Last day of month', value: 'last' },
]

export const SCHEDULES: Record<string, ScheduleDefinition> = {
  every_budget: {
    type: 'every_budget',
    name: 'Every budget',
    description: 'Occurs once in every budget period',
    requiredFields: [],
  },

  weekly: {
    type: 'weekly',
    name: 'Weekly',
    description: 'Occurs every week on a specific day',
    requiredFields: [
      {
        name: 'scheduleData',
        type: 'group',
        fields: [
          {
            name: 'dayOfWeek',
            type: 'select',
            required: true,
            options: DAYS_OF_WEEK_OPTIONS,
            admin: {
              description: 'Which day of the week does this occur?',
            },
          },
        ],
      },
    ],
  },

  biweekly: {
    type: 'biweekly',
    name: 'Bi-weekly',
    description: 'Occurs every two weeks, counted from a date',
    requiredFields: [
      {
        name: 'scheduleData',
        type: 'group',
        fields: [
          {
            name: 'anchorDate',
            type: 'date',
            required: true,
            admin: {
              description: 'Any day it happens. It repeats every two weeks from there.',
              date: {
                pickerAppearance: 'dayOnly',
              },
            },
          },
        ],
      },
    ],
  },

  monthly: {
    type: 'monthly',
    name: 'Monthly',
    description: 'Occurs every month on a specific day',
    requiredFields: [
      {
        name: 'scheduleData',
        type: 'group',
        fields: [
          {
            name: 'dayOfMonth',
            type: 'select',
            required: true,
            options: DAYS_OF_MONTH_OPTIONS,
            admin: {
              description: 'Which day of the month does this occur?',
            },
          },
        ],
      },
    ],
  },

  bimonthly_1_15: {
    type: 'bimonthly_1_15',
    name: 'Bi-monthly (1st and 15th)',
    description: 'Occurs on the 1st and 15th of each month',
    requiredFields: [], // No additional fields needed
  },

  bimonthly_15_last: {
    type: 'bimonthly_15_last',
    name: 'Bi-monthly (15th and last day)',
    description: 'Occurs on the 15th and last day of each month',
    requiredFields: [], // No additional fields needed
  },

  quarterly: {
    type: 'quarterly',
    name: 'Quarterly',
    description: 'Occurs every three months',
    requiredFields: [
      {
        name: 'scheduleData',
        type: 'group',
        fields: [
          {
            name: 'anchorDate',
            type: 'date',
            required: true,
            admin: {
              description: 'When did/will this first occur? (e.g., Jan 1, Apr 1, Jul 1, Oct 1)',
              date: {
                pickerAppearance: 'dayOnly',
              },
            },
          },
        ],
      },
    ],
  },

  semiannually: {
    type: 'semiannually',
    name: 'Semi-annually',
    description: 'Occurs every six months',
    requiredFields: [
      {
        name: 'scheduleData',
        type: 'group',
        fields: [
          {
            name: 'anchorDate',
            type: 'date',
            required: true,
            admin: {
              description: 'When did/will this first occur?',
              date: {
                pickerAppearance: 'dayOnly',
              },
            },
          },
        ],
      },
    ],
  },

  annually: {
    type: 'annually',
    name: 'Annually',
    description: 'Occurs once per year on a specific date',
    requiredFields: [
      {
        name: 'scheduleData',
        type: 'group',
        fields: [
          {
            name: 'month',
            type: 'select',
            required: true,
            options: MONTHS_OPTIONS,
            admin: {
              description: 'Which month does this occur?',
            },
          },
          {
            name: 'dayOfMonth',
            type: 'select',
            required: true,
            options: DAYS_OF_MONTH_OPTIONS,
            admin: {
              description: 'Which day of the month? (or last day)',
            },
          },
        ],
      },
    ],
  },
}

/**
 * Get a schedule definition by type
 */
export function getSchedule(type: string): ScheduleDefinition | undefined {
  return SCHEDULES[type]
}

/**
 * Options for schedules that follow dates of their own, such as budget periods and interest
 */
export function getScheduleOptions(): { label: string; value: DatedScheduleType }[] {
  return Object.values(SCHEDULES).flatMap(({ name, type }) =>
    type === 'every_budget' ? [] : [{ label: name, value: type }],
  )
}

/**
 * Options for recurring items, which can also follow the budget period
 */
export function getRecurringScheduleOptions(): { label: string; value: ScheduleType }[] {
  return Object.values(SCHEDULES).map(({ name, type }) => ({ label: name, value: type }))
}

/**
 * Check if a schedule type requires additional detail fields
 */
export function scheduleRequiresDetails(scheduleType: string): boolean {
  const schedule = SCHEDULES[scheduleType]
  if (!schedule) return false

  // Check if the schedule has any fields in scheduleData group
  return schedule.requiredFields.some((field) => {
    if (field.type === 'group' && 'name' in field && field.name === 'scheduleData') {
      return field.fields && field.fields.length > 0
    }
    return false
  })
}

/**
 * Extract all unique schedule detail fields from registry definitions
 * Returns fields with conditions based on scheduleType
 */
export function getScheduleDetailFields(): Field[] {
  // Collect all unique fields from all schedule types
  const fieldMap = new Map<string, Field>()

  Object.values(SCHEDULES).forEach((schedule) => {
    schedule.requiredFields.forEach((field) => {
      if (field.type === 'group' && 'name' in field && field.name === 'scheduleData') {
        // Extract fields from the scheduleData group
        field.fields?.forEach((nestedField) => {
          if ('name' in nestedField) {
            const fieldName = nestedField.name
            if (!fieldMap.has(fieldName)) {
              // Keep the field as-is, including the 'required' property
              fieldMap.set(fieldName, nestedField as Field)
            }
          }
        })
      }
    })
  })

  // Now add conditions to each field based on which schedules use them
  const fields = Array.from(fieldMap.values()).map((field) => {
    const fieldName = 'name' in field ? field.name : ''
    const schedulesUsingField: string[] = []

    // Find which schedules use this field
    Object.values(SCHEDULES).forEach((schedule) => {
      schedule.requiredFields.forEach((reqField) => {
        if (reqField.type === 'group' && 'name' in reqField && reqField.name === 'scheduleData') {
          reqField.fields?.forEach((nestedField) => {
            if ('name' in nestedField && nestedField.name === fieldName) {
              schedulesUsingField.push(schedule.type)
            }
          })
        }
      })
    })

    // Add condition to show field only when relevant scheduleType is selected
    // The 'required' property is preserved, so Payload will validate it when visible
    return {
      ...field,
      admin: {
        ...(field.admin || {}),
        condition: (data: Record<string, unknown>) =>
          schedulesUsingField.includes(data.scheduleType as string),
      },
    } as Field
  })

  return fields
}
