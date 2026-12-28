import type { Access, CollectionConfig } from 'payload'

/** Only logged-in users. */
export const authenticated: Access = ({ req }) => Boolean(req.user)

/** Every operation requires a login. Use this for all app collections. */
export const authenticatedOnly = {
  create: authenticated,
  read: authenticated,
  update: authenticated,
  delete: authenticated,
} satisfies CollectionConfig['access']
