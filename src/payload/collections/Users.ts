import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'

export const Users: CollectionConfig = {
  slug: 'users',
  access: authenticatedOnly,
  admin: {
    useAsTitle: 'email',
    group: '⚙️ System',
  },
  auth: true,
  fields: [
    // Email added by default
  ],
}
