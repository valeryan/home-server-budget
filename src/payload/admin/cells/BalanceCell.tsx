'use client'

import { formatBalance } from '@/domain/accounts/balance'

interface BalanceCellProps {
  cellData: number | null | undefined
  rowData?: { accountType?: string }
}

export function BalanceCell({ cellData, rowData }: BalanceCellProps) {
  return <span>{cellData == null ? '-' : formatBalance(rowData?.accountType, cellData)}</span>
}
