import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'

export const Payees: CollectionConfig = {
  slug: 'payees',
  admin: {
    useAsTitle: 'name',
    description: 'People and companies you transact with',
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
