import { useId } from 'react'

/** The title bar mark: same drawing as assets/corewright-mark-20.svg, which is placed on whole pixels at 20 px. */
export function Logo({ size = 20 }: { size?: number }) {
  const plate = useId()
  return (
    <svg width={size} height={size} viewBox="0 0 20 20" aria-hidden="true">
      <defs>
        <linearGradient id={plate} x1="0" y1="0" x2=".4" y2="1">
          <stop offset="0" stopColor="#6875FF" />
          <stop offset="1" stopColor="#2F35B4" />
        </linearGradient>
      </defs>
      <rect width="20" height="20" rx="4.5" fill={`url(#${plate})`} />
      <path d="M15.15 14.18 A6.25 6.25 0 1 1 15.15 5.82" fill="none" stroke="#FFFFFF" strokeWidth="2.5" strokeLinecap="round" />
      <rect x="9" y="7" width="3" height="6" rx="1.2" fill="#5CFFCB" />
    </svg>
  )
}
