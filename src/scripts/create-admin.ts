/**
 * Create an admin user from the command line: `npm run create-admin`
 *
 * Prompts for an email and password, or reads ADMIN_EMAIL and ADMIN_PASSWORD.
 */
import config from '@payload-config'
import { createInterface } from 'node:readline/promises'
import { Writable } from 'node:stream'
import { getPayload } from 'payload'

const MIN_PASSWORD_LENGTH = 12

async function ask(question: string, { hidden = false } = {}): Promise<string> {
  let muted = false
  const output = new Writable({
    write(chunk, _encoding, done) {
      if (!muted) process.stdout.write(chunk)
      done()
    },
  })
  const prompt = createInterface({ input: process.stdin, output, terminal: true })
  const answer = prompt.question(question)
  muted = hidden
  const value = await answer
  prompt.close()
  if (hidden) process.stdout.write('\n')
  return value
}

async function createAdmin() {
  const fromEnv = process.env.ADMIN_EMAIL && process.env.ADMIN_PASSWORD
  if (!fromEnv && !process.stdin.isTTY) {
    throw new Error('Run in an interactive terminal, or set ADMIN_EMAIL and ADMIN_PASSWORD.')
  }

  const email = (process.env.ADMIN_EMAIL || (await ask('Email: '))).trim()
  const password = process.env.ADMIN_PASSWORD || (await ask('Password: ', { hidden: true }))

  if (password.length < MIN_PASSWORD_LENGTH) {
    throw new Error(`Password must be at least ${MIN_PASSWORD_LENGTH} characters.`)
  }
  if (!fromEnv && password !== (await ask('Confirm password: ', { hidden: true }))) {
    throw new Error('Passwords do not match.')
  }

  const payload = await getPayload({ config })
  await payload.create({ collection: 'users', data: { email, password } })
  console.log(`Created admin user ${email}`)
}

try {
  await createAdmin()
  process.exit(0)
} catch (error) {
  console.error(error instanceof Error ? error.message : error)
  process.exit(1)
}
