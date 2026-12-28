import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'

export const IncomeCategories: CollectionConfig = {
  slug: 'income-categories',
  admin: {
    useAsTitle: 'name',
    description: '✅ Auto-seeded • Income categories (edit or add more as needed)',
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
