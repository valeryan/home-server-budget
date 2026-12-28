import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'

export const ExpenseCategories: CollectionConfig = {
  slug: 'expense-categories',
  admin: {
    useAsTitle: 'name',
    description: '✅ Auto-seeded • Expense categories (edit or add more as needed)',
    group: '⚙️ System',
  },
  access: authenticatedOnly,
  fields: [
    {
      name: 'name',
      type: 'text',
      required: true,
    },
    {
      name: 'description',
      type: 'textarea',
    },
  ],
}
