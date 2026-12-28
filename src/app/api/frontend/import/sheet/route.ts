import { countLineUse, parseBudgetSheet, suggestPayees } from '@/domain/import/parseBudgetSheet'
import type { ParsedWorkbook } from '@/domain/import/types'
import { getPayloadClient } from '@/payload/client'
import { NextRequest, NextResponse } from 'next/server'
import readExcelFile from 'read-excel-file/node'

const MAX_BYTES = 10 * 1024 * 1024

/** Reads a spreadsheet and returns the bills found on each tab. Saves nothing from it. */
export async function POST(request: NextRequest) {
  const payload = await getPayloadClient()
  const { user } = await payload.auth({ headers: request.headers })
  if (!user) {
    return NextResponse.json({ error: 'Unauthorized' }, { status: 401 })
  }

  const file = (await request.formData()).get('file')
  if (!(file instanceof File)) {
    return NextResponse.json({ error: 'Choose a spreadsheet to import.' }, { status: 400 })
  }
  if (file.size > MAX_BYTES) {
    return NextResponse.json({ error: 'That file is larger than 10 MB.' }, { status: 400 })
  }

  let tabs
  try {
    tabs = await readExcelFile(Buffer.from(await file.arrayBuffer()))
  } catch (error) {
    payload.logger.warn({ err: error }, 'Could not read an imported spreadsheet')
    return NextResponse.json(
      {
        error:
          'That file could not be read. Export it as .xlsx first: in Numbers, choose File > Export To > Excel.',
      },
      { status: 400 },
    )
  }

  const all = { depth: 0, pagination: false } as const
  const [income, expense] = await Promise.all([
    payload.find({ collection: 'income-categories', ...all }),
    payload.find({ collection: 'expense-categories', ...all }),
  ])
  const context = {
    use: countLineUse(tabs.map((tab) => tab.data)),
    categories: {
      income: income.docs.map(({ name }) => name),
      expense: expense.docs.map(({ name }) => name),
    },
  }

  const budgetTabs = tabs.flatMap((tab) => {
    const sheet = parseBudgetSheet(tab.sheet, tab.data, context)
    return sheet ? { sheet, rows: tab.data } : []
  })
  if (budgetTabs.length === 0) {
    return NextResponse.json(
      {
        error:
          'No tab in that file has the INCOME and EXPENSES lists from the weekly budget template.',
      },
      { status: 400 },
    )
  }

  return NextResponse.json({
    sheets: budgetTabs.map(({ sheet }) => sheet),
    payees: suggestPayees(budgetTabs.map(({ rows }) => rows)),
  } satisfies ParsedWorkbook)
}
