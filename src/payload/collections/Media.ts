import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'

export const Media: CollectionConfig = {
  slug: 'media',
  admin: {
    group: '⚙️ System',
  },
  access: authenticatedOnly,
  fields: [
    {
      name: 'alt',
      type: 'text',
      required: true,
    },
  ],
  upload: true,
}
