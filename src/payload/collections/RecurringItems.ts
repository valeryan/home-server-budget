import type { CollectionConfig } from 'payload'
import {
  getRecurringScheduleOptions,
  getScheduleDetailFields,
  scheduleRequiresDetails,
} from '@/domain/schedules'
import { authenticatedOnly } from '@/payload/access'

/** Normalize a date value to UTC midnight so browser-timezone offsets don't shift it by a day */
function toUtcMidnight(value: unknown): string | undefined {
  if (!value) return undefined
  const d = new Date(String(value))
  if (isNaN(d.getTime())) return undefined
  const y = d.getUTCFullYear()
  const m = String(d.getUTCMonth() + 1).padStart(2, '0')
  const day = String(d.getUTCDate()).padStart(2, '0')
  return `${y}-${m}-${day}T00:00:00.000Z`
}

type TransferData = Partial<Record<'itemType' | 'account' | 'fromAccount' | 'toAccount', unknown>>

/** Both ends of a transfer are needed, or it would not show up in any budget */
const validateTransferAccount = (
  value: unknown,
  { siblingData: { itemType, fromAccount, toAccount } }: { siblingData: TransferData },
) => {
  if (itemType !== 'transfer') return true
  if (!value) return 'Choose an account.'
  return String(fromAccount) !== String(toAccount) || 'Choose two different accounts.'
}

export const RecurringItems: CollectionConfig = {
  slug: 'recurring-items',
  admin: {
    useAsTitle: 'name',
    description: 'Recurring income, expenses, and transfers',
    group: '⚙️ System',

    defaultColumns: ['name', 'itemType', 'category', 'payee', 'amount', 'account', 'scheduleType'],
    listSearchableFields: ['name'],
  },
  access: authenticatedOnly,
  hooks: {
    beforeChange: [
      ({ data, originalDoc }) => {
        if (data.anchorDate) data.anchorDate = toUtcMidnight(data.anchorDate)

        const next = {
          ...(originalDoc && typeof originalDoc === 'object' ? originalDoc : {}),
          ...(data && typeof data === 'object' ? data : {}),
        } as {
          itemType?: string
          expenseMode?: string
          expenseCategory?: unknown
          account?: unknown
          fromAccount?: unknown
          toAccount?: unknown
        }

        // Turning an item into a transfer keeps the account it already had as one end
        if (next.itemType === 'transfer') {
          const account = next.account || originalDoc?.account
          if (originalDoc?.itemType === 'income') data.toAccount = next.toAccount || account
          else data.fromAccount = next.fromAccount || account
          data.account = null
        }

        if (next.itemType === 'expense' && !next.expenseMode) {
          data.expenseMode = 'single'
        }

        if (next.itemType === 'expense' && next.expenseMode === 'fund') {
          if (!next.expenseCategory) {
            throw new Error('A spending limit needs an expense category.')
          }

          data.payee = null
          data.hasBalance = false
        }

        return data
      },
    ],
  },
  fields: [
    {
      name: 'category',
      type: 'text',
      admin: {
        hidden: true,
        components: {
          Cell: '@/payload/admin/cells/RecurringItemCategoryCell#RecurringItemCategoryCell',
        },
      },
    },
    {
      name: 'itemType',
      type: 'select',
      required: true,
      options: [
        { label: 'Income', value: 'income' },
        { label: 'Expense', value: 'expense' },
        { label: 'Transfer', value: 'transfer' },
      ],
      admin: {
        description: 'What type of recurring item is this?',
      },
    },
    {
      name: 'name',
      type: 'text',
      required: true,
    },
    {
      name: 'amount',
      type: 'number',
      required: true,
      min: 0,
      admin: {
        components: {
          Cell: '@/payload/admin/cells/CurrencyCell#CurrencyCell',
        },
      },
    },
    // Income-specific fields
    {
      name: 'incomeCategory',
      type: 'relationship',
      relationTo: 'income-categories',
      admin: {
        description: 'Income category',
        condition: (data) => data.itemType === 'income',
      },
    },
    // Expense-specific fields
    {
      name: 'expenseMode',
      label: 'Expense Type',
      type: 'select',
      defaultValue: 'single',
      options: [
        { label: 'Bill', value: 'single' },
        { label: 'Spending limit', value: 'fund' },
      ],
      admin: {
        description:
          'Bill: one payment when it’s due, like rent or electric. Spending limit: the most to spend across several purchases, like groceries or gas.',
        condition: (data) => data.itemType === 'expense',
      },
    },
    {
      name: 'expenseCategory',
      type: 'relationship',
      relationTo: 'expense-categories',
      admin: {
        description: 'Expense category',
        condition: (data) => data.itemType === 'expense',
      },
    },
    // Income & Expense common field
    {
      name: 'payee',
      type: 'relationship',
      relationTo: 'payees',
      admin: {
        description: 'Who you pay (expense) or who pays you (income)',
        condition: (data) =>
          data.itemType === 'income' ||
          (data.itemType === 'expense' && data.expenseMode !== 'fund'),
      },
    },
    // Income & Expense: single account
    {
      name: 'account',
      type: 'relationship',
      relationTo: 'accounts',
      admin: {
        description: 'Account this income is deposited to or expense is paid from',
        condition: (data) => data.itemType === 'income' || data.itemType === 'expense',
      },
    },
    // Transfer-specific fields
    {
      name: 'fromAccount',
      type: 'relationship',
      relationTo: 'accounts',
      // While the item still has its old account, saving fills this in from it
      validate: (value: unknown, options: { siblingData: TransferData }) =>
        (!value && Boolean(options.siblingData.account)) || validateTransferAccount(value, options),
      admin: {
        description:
          'Account to transfer from. When you turn an expense into a transfer, leave this empty to keep its account.',
        condition: (data) => data.itemType === 'transfer',
      },
    },
    {
      name: 'toAccount',
      type: 'relationship',
      relationTo: 'accounts',
      validate: validateTransferAccount,
      admin: {
        description: 'Account to transfer to',
        condition: (data) => data.itemType === 'transfer',
      },
    },
    // Expense-specific: balance tracking
    {
      name: 'hasBalance',
      type: 'checkbox',
      defaultValue: false,
      admin: {
        description: 'Does this expense have a balance to track (e.g., credit card, loan)?',
        condition: (data) => data.itemType === 'expense' && data.expenseMode !== 'fund',
      },
    },
    {
      name: 'balance',
      type: 'group',
      admin: {
        condition: (data, siblingData) =>
          siblingData?.itemType === 'expense' && siblingData?.hasBalance,
      },
      fields: [
        {
          name: 'currentBalance',
          type: 'number',
          defaultValue: 0,
        },
        {
          name: 'interestRate',
          type: 'number',
          admin: {
            description: 'Annual interest rate (e.g., 18.5 for 18.5%)',
          },
        },
      ],
    },
    // Schedule - grouped visually with border
    {
      type: 'group',
      admin: {
        style: {
          borderTop: '1px solid var(--theme-elevation-150)',
          borderBottom: '1px solid var(--theme-elevation-150)',
          paddingTop: '1.5rem',
          paddingBottom: '1.5rem',
          marginTop: '1.5rem',
          marginBottom: '1.5rem',
        },
      },
      fields: [
        {
          type: 'ui',
          name: 'recurringScheduleLabel',
          admin: {
            components: {
              Field: '@/payload/admin/fields/FieldsetLabel#RecurringScheduleLabel',
            },
          },
        },
        {
          name: 'scheduleType',
          type: 'select',
          required: true,
          options: getRecurringScheduleOptions(),
          admin: {
            description:
              'How often this occurs. "Every budget" adds it to every budget period, so it needs no date.',
          },
        },
        {
          type: 'ui',
          name: 'scheduleDetailsLabel',
          admin: {
            components: {
              Field: '@/payload/admin/fields/FieldsetLabel#ScheduleDetailsLabel',
            },
            condition: (data) => !!data.scheduleType && scheduleRequiresDetails(data.scheduleType),
          },
        },
        ...getScheduleDetailFields(),
      ],
    },
    // Universal fields
    {
      name: 'isActive',
      type: 'checkbox',
      defaultValue: true,
      admin: {
        description: 'Inactive items will not be included in new budget periods',
      },
    },
    {
      name: 'notes',
      type: 'textarea',
    },
  ],
}
