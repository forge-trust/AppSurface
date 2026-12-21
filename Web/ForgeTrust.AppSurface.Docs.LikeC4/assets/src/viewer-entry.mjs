import React, { useEffect, useState, useSyncExternalStore } from 'react'
import { createRoot } from 'react-dom/client'
import { LayoutGroup, MotionConfig } from 'motion/react'
import plexSansBytes from '@fontsource-variable/ibm-plex-sans/files/ibm-plex-sans-latin-wght-normal.woff2'
import { ArchiveStyle } from '@appsurface/likec4/archive-style.mjs'
import viewerCss from '@appsurface/likec4/viewer.css' with { type: 'text' }

/* likec4-model-imports */

const providerId = 'likec4'
const assetId = '__APPSURFACE_LIKEC4_ASSET_ID__'
const payloadAttribute = 'data-appsurfacedocs-fence-payload'
const mountSelector = `[data-appsurfacedocs-fence-provider][${payloadAttribute}]`
const mountRegistryKey = Symbol.for(`forgetrust.appsurface.docs.likec4.mounts.${assetId}`)
const mountRegistry = globalThis[mountRegistryKey] ?? {
  mountedRoots: new Map(),
  unavailableRoots: new WeakSet(),
  nextLayoutGroupId: 0,
}
if (!globalThis[mountRegistryKey]) {
  Object.defineProperty(globalThis, mountRegistryKey, { value: mountRegistry })
}
const { mountedRoots, unavailableRoots } = mountRegistry
const viewerStyle = React.createElement(ArchiveStyle, null, viewerCss)
const prefersDark = window.matchMedia('(prefers-color-scheme: dark)')

// Docs uses "light dark" for System. LikeC4 otherwise picks the first listed scheme.
function docsColorScheme() {
  const scheme = getComputedStyle(document.documentElement).colorScheme
  if (scheme === 'dark' || scheme === 'light') return scheme
  return prefersDark.matches ? 'dark' : 'light'
}

function subscribeToTheme(update) {
  const observer = new MutationObserver(update)
  observer.observe(document.documentElement, { attributeFilter: ['data-as-theme-mode', 'data-docs-theme-preset', 'style'] })
  prefersDark.addEventListener('change', update)
  return () => {
    observer.disconnect()
    prefersDark.removeEventListener('change', update)
  }
}

const fontFace = new FontFace(
  'IBM Plex Sans Variable',
  plexSansBytes,
  { style: 'normal', weight: '100 700', display: 'swap' },
)
document.fonts.add(fontFace)
void fontFace.load().catch(() => {})

function showUnavailable(root) {
  unavailableRoots.add(root)
  const message = document.createElement('p')
  message.textContent = 'The architecture viewer is unavailable.'
  message.setAttribute('role', 'status')
  root.replaceChildren(message)
}

function mount(root) {
  if (mountedRoots.has(root) || unavailableRoots.has(root)) return

  let payload
  try {
    payload = JSON.parse(root.getAttribute(payloadAttribute) ?? '')
  } catch {
    showUnavailable(root)
    return
  }

  const Model = models.get(payload?.projectName)
  if (payload?.schemaVersion !== 1 || !Model?.views.has(payload.viewId)) {
    showUnavailable(root)
    return
  }

  const viewer = document.createElement('div')
  // Keep all viewer layers, including popovers, below the sticky Docs outline.
  viewer.style.isolation = 'isolate'
  viewer.style.containerType = 'inline-size'
  root.replaceChildren(viewer)

  const reactRoot = createRoot(viewer)
  const layoutGroupId = `likec4-mount-${++mountRegistry.nextLayoutGroupId}`
  const accessibilityObserver = observeStartControl(viewer)
  mountedRoots.set(root, { reactRoot, accessibilityObserver })
  const navigationState = { Model, payload }
  reactRoot.render(React.createElement(LikeC4Mount, { navigationState, layoutGroupId }))
}

function unmount(root, mountRecord) {
  mountRecord.accessibilityObserver.disconnect()
  mountRecord.reactRoot.unmount()
  mountedRoots.delete(root)
}

function mountIfOwned(root) {
  if (root.getAttribute('data-appsurfacedocs-fence-provider') === providerId
    && root.getAttribute('data-appsurfacedocs-fence-asset') === assetId) {
    mount(root)
  }
}

function observeStartControl(viewer) {
  const observedRoots = new WeakSet()
  const observer = new MutationObserver(labelStartControl)

  function labelStartControl() {
    const roots = [viewer]
    for (let index = 0; index < roots.length; index += 1) {
      const currentRoot = roots[index]
      if (!observedRoots.has(currentRoot)) {
        observer.observe(currentRoot, {
          childList: true,
          subtree: true,
          characterData: true,
          attributes: true,
          attributeFilter: ['aria-label', 'aria-labelledby', 'title'],
        })
        observedRoots.add(currentRoot)
      }

      for (const element of currentRoot.querySelectorAll('*')) {
        if (element.shadowRoot) roots.push(element.shadowRoot)
      }

      for (const button of currentRoot.querySelectorAll('button')) {
        if (button.textContent?.replace(/\s+/g, ' ').trim() !== 'Start') continue
        if (button.getAttribute('aria-label')?.trim()) continue
        if (button.getAttribute('aria-labelledby')?.trim()) continue
        if (button.getAttribute('title')?.trim()) continue

        button.setAttribute('aria-label', 'Start')
      }
    }
  }

  labelStartControl()
  return observer
}

function LikeC4Mount({ navigationState, layoutGroupId }) {
  const { Model, payload } = navigationState
  const [viewId, setViewId] = useState(payload.viewId)
  const colorScheme = useSyncExternalStore(subscribeToTheme, docsColorScheme)
  const viewInfo = Model.views.get(viewId)
  const viewType = viewInfo?.type
  const requestedVariant = viewType === 'dynamic' ? viewInfo.variant : undefined
  const [dynamicViewVariant, setDynamicViewVariant] = useState(requestedVariant)

  // LikeC4 processes variant switches before view changes. Switching both in one
  // render can restore the previous diagram. Apply the layout after navigation.
  useEffect(() => {
    setDynamicViewVariant(requestedVariant)
  }, [requestedVariant])

  function onNavigateTo(nextViewId) {
    if (!Model.views.has(nextViewId)) return

    setViewId(nextViewId)
  }

  const likeC4 = React.createElement(Model.ReactLikeC4, {
    viewId,
    colorScheme,
    onNavigateTo,
    dynamicViewVariant,
    enableDynamicViewWalkthrough: viewType === 'dynamic',
    enableElementDetails: true,
    enableRelationshipDetails: true,
    controls: true,
    pannable: true,
    zoomable: true,
    showNavigationButtons: true,
    injectFontCss: false,
    fitView: true,
    // The toolbar occupies its own row, so fit only needs a gutter around the model.
    fitViewPadding: '20px',
    style: { width: '100%', height: 'clamp(22rem, min(72svh, 95cqw + 4rem), 52rem)' },
  }, viewerStyle)

  return React.createElement(MotionConfig, { reducedMotion: 'user' },
    React.createElement(LayoutGroup, { id: layoutGroupId }, likeC4),
  )
}

function scan() {
  for (const [element, mountRecord] of mountedRoots) {
    if (!element.isConnected) {
      unmount(element, mountRecord)
    }
  }

  for (const element of document.querySelectorAll(mountSelector)) {
    mountIfOwned(element)
  }
}

function isInsideManagedRoot(target) {
  for (let current = target; current; current = current.parentNode ?? current.host ?? null) {
    if (mountedRoots.has(current) || unavailableRoots.has(current)) return true
  }
  return false
}

function collectMountRoots(node, roots) {
  if (node.nodeType !== Node.ELEMENT_NODE && node.nodeType !== Node.DOCUMENT_FRAGMENT_NODE) return
  if (node.nodeType === Node.ELEMENT_NODE && node.matches(mountSelector)) roots.add(node)
  for (const root of node.querySelectorAll(mountSelector)) roots.add(root)
}

function handleDocumentMutations(records) {
  const addedRoots = new Set()
  const removedSubtrees = []

  for (const record of records) {
    if (isInsideManagedRoot(record.target)) continue
    for (const node of record.addedNodes) collectMountRoots(node, addedRoots)
    for (const node of record.removedNodes) {
      if (typeof node.contains === 'function') removedSubtrees.push(node)
    }
  }

  if (removedSubtrees.length > 0) {
    for (const [root, mountRecord] of mountedRoots) {
      if (root.isConnected) continue
      if (removedSubtrees.some(subtree => subtree === root || subtree.contains(root))) {
        unmount(root, mountRecord)
      }
    }
  }

  for (const root of addedRoots) {
    if (root.isConnected) mountIfOwned(root)
  }
}

const observer = new MutationObserver(handleDocumentMutations)
observer.observe(document.documentElement, { childList: true, subtree: true })
document.addEventListener('turbo:load', scan)
document.addEventListener('turbo:render', scan)
if (document.readyState === 'loading') {
  document.addEventListener('DOMContentLoaded', scan, { once: true })
} else {
  scan()
}
