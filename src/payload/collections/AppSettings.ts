import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'

export const AppSettings: CollectionConfig = {
  slug: 'app-settings',
  admin: {
    useAsTitle: 'id',
    group: '⚙️ System',
    hidden: true,
  },
  access: authenticatedOnly,
  fields: [
    {
      name: 'wizardComplete',
      type: 'checkbox',
      defaultValue: false,
      admin: {
        description: 'Marks whether the initial setup wizard has been completed.',
      },
    },
  ],
}
