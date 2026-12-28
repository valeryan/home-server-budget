import { createBills } from '@/domain/import/createBills'
import { getPayloadClient } from '@/payload/client'
import { NextRequest, NextResponse } from 'next/server'

export async function POST(request: NextRequest) {
  const payload = await getPayloadClient()
  const { user } = await payload.auth({ headers: request.headers })
  if (!user) {
    return NextResponse.json({ error: 'Unauthorized' }, { status: 401 })
  }

  try {
    const { bills, categories = [] } = await request.json()
    if (!Array.isArray(bills) || !Array.isArray(categories) || bills.length === 0) {
      return NextResponse.json({ error: 'Choose at least one bill.' }, { status: 400 })
    }

    return NextResponse.json(await createBills(payload, bills, categories), { status: 201 })
  } catch (error) {
    const message = error instanceof Error ? error.message : 'Import failed'
    return NextResponse.json({ error: message }, { status: 400 })
  }
}
