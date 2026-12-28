import type { CollectionConfig } from 'payload'
import { authenticatedOnly } from '@/payload/access'

export const Users: CollectionConfig = {
  slug: 'users',
  access: authenticatedOnly,
  endpoints: [
    {
      // Turns off Payload's built-in endpoint that lets a visitor create the first user.
      // The first user is created with `npm run create-admin`; after that, logged-in
      // users can add more from the admin.
      path: '/first-register',
      method: 'post',
      handler: () => Response.json({ message: 'Not Found' }, { status: 404 }),
    },
  ],
  admin: {
    useAsTitle: 'email',
    group: '⚙️ System',
  },
  auth: true,
  fields: [
    // Email added by default
  ],
}
