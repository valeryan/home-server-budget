import { Forbidden, type CollectionBeforeValidateHook } from 'payload'

/**
 * Payload lets an anonymous visitor create the first user over HTTP, which bypasses
 * collection access rules. On a public server that means whoever arrives first owns
 * the app, so anonymous creation is only allowed from server code (`npm run create-admin`).
 */
export const blockPublicSignup: CollectionBeforeValidateHook = ({ data, operation, req }) => {
  if (operation === 'create' && !req.user && req.payloadAPI !== 'local') {
    throw new Forbidden(req.t)
  }
  return data
}
