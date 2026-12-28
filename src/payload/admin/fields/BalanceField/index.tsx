'use client'

import { flipIfOwed, isDebtAccount } from '@/domain/accounts/balance'
import { FieldDescription, FieldLabel, useField, useFormFields } from '@payloadcms/ui'
import type { NumberFieldClientComponent } from 'payload'
import { useEffect, useRef } from 'react'

/** An account balance, entered and shown as the amount owed when the account is a debt */
export const BalanceField: NumberFieldClientComponent = ({ field, path, readOnly }) => {
  const { value, setValue } = useField<number | null>({ path })
  const accountType = useFormFields(([fields]) => fields.accountType?.value as string | undefined)
  const isDebt = isDebtAccount(accountType)
  const wasDebt = useRef(isDebt)
  const disabled = Boolean(readOnly || field.admin?.readOnly)

  // Keep the number as typed when the account type is chosen after it
  useEffect(() => {
    if (wasDebt.current === isDebt) return
    wasDebt.current = isDebt
    if (!disabled && value) setValue(-value)
  }, [disabled, isDebt, setValue, value])

  const label = isDebt
    ? field.name === 'startingBalance'
      ? 'Starting Amount Owed'
      : 'Amount Owed'
    : field.label

  return (
    <div className="field-type number">
      <FieldLabel label={label} path={path} required={field.required} />
      <input
        id={`field-${path}`}
        type="number"
        step="any"
        disabled={disabled}
        value={value == null ? '' : flipIfOwed(accountType, value)}
        onChange={(e) =>
          setValue(
            Number.isNaN(e.target.valueAsNumber)
              ? null
              : flipIfOwed(accountType, e.target.valueAsNumber),
          )
        }
      />
      <FieldDescription description={field.admin?.description} path={path} />
    </div>
  )
}
