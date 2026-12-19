import { jsx } from 'react/jsx-runtime'

export function ArchiveStyle({ children, dangerouslySetInnerHTML }) {
  const css = dangerouslySetInnerHTML?.__html ?? children
  return jsx('span', {
    hidden: true,
    ref(anchor) {
      if (!anchor || typeof css !== 'string' || !css) return undefined
      const root = anchor.getRootNode()
      const styles = new CSSStyleSheet()
      styles.replaceSync(css)
      root.adoptedStyleSheets = [...root.adoptedStyleSheets, styles]
      return () => {
        root.adoptedStyleSheets = root.adoptedStyleSheets.filter(existing => existing !== styles)
      }
    },
  })
}
