import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'
import { blockPublicSignup } from '@/payload/hooks/blockPublicSignup'

export const Users: CollectionConfig = {
  slug: 'users',
  access: authenticatedOnly,
  hooks: {
    beforeValidate: [blockPublicSignup],
  },
  admin: {
    useAsTitle: 'email',
    group: '⚙️ System',
  },
  auth: true,
  fields: [
    // Email added by default
  ],
}
