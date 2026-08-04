// Read a CSS custom property from :root so charts can use theme tokens
// without each view redefining the helper.
export function getCssVar(token, fallback = '') {
  if (typeof window === 'undefined' || !document?.documentElement) return fallback
  const value = getComputedStyle(document.documentElement).getPropertyValue(token)
  return value ? value.trim() : fallback
}

export function themeColors() {
  return {
    finance: getCssVar('--accent-finance', '#d8a657'),
    financeSoft: getCssVar('--accent-finance-soft', '#493c29'),
    positive: getCssVar('--state-positive', '#76b39d'),
    positiveSoft: getCssVar('--state-positive-soft', '#263b36'),
    attention: getCssVar('--state-attention', '#d6a05b'),
    attentionSoft: getCssVar('--state-attention-soft', '#463a29'),
    negative: getCssVar('--state-negative', '#d97a70'),
    negativeSoft: getCssVar('--state-negative-soft', '#462e2c'),
    info: getCssVar('--state-info', '#82a7b8'),
    infoSoft: getCssVar('--state-info-soft', '#243036'),
    text: getCssVar('--text-strong', '#f1eee7'),
    textBody: getCssVar('--text-body', '#c3c7c2'),
    textMuted: getCssVar('--text-muted', '#a7ada9'),
    textFaint: getCssVar('--text-faint', '#747d7b'),
    border: getCssVar('--border-subtle', '#343d3d'),
    borderStrong: getCssVar('--border-strong', '#4a5553'),
    surfacePanel: getCssVar('--surface-panel', '#1d2325'),
    surfaceRaised: getCssVar('--surface-raised', '#242c2d')
  }
}
