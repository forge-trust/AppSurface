import React, { useState } from 'react'
import { createRoot } from 'react-dom/client'
import { LayoutGroup, MotionConfig } from 'motion/react'
import plexSansBytes from '@fontsource-variable/ibm-plex-sans/files/ibm-plex-sans-latin-wght-normal.woff2'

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

  const Model = models.get(payload.projectName)
  if (!Model || payload.schemaVersion !== 1 || typeof payload.viewId !== 'string') {
    showUnavailable(root)
    return
  }

  const viewer = document.createElement('div')
  viewer.style.width = '100%'
  viewer.style.height = 'min(72vh, 52rem)'
  viewer.style.minHeight = '30rem'
  root.replaceChildren(viewer)

  const reactRoot = createRoot(viewer)
  const layoutGroupId = `likec4-mount-${++mountRegistry.nextLayoutGroupId}`
  const mountRecord = { reactRoot, accessibilityObserver: null, observedRoots: new WeakSet() }
  mountRecord.accessibilityObserver = new MutationObserver(() => labelStartControl(viewer, mountRecord))
  mountRecord.accessibilityObserver.observe(viewer, {
    childList: true,
    subtree: true,
    characterData: true,
  })
  mountedRoots.set(root, mountRecord)
  const navigationState = { Model, payload }
  reactRoot.render(React.createElement(LikeC4Mount, { navigationState, layoutGroupId }))
  labelStartControl(viewer, mountRecord)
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

function labelStartControl(viewer, mountRecord) {
  const roots = [viewer]
  for (let index = 0; index < roots.length; index += 1) {
    const currentRoot = roots[index]
    if (!mountRecord.observedRoots.has(currentRoot)) {
      mountRecord.accessibilityObserver.observe(currentRoot, {
        childList: true,
        subtree: true,
        characterData: true,
        attributes: true,
        attributeFilter: ['aria-label', 'aria-labelledby', 'title'],
      })
      mountRecord.observedRoots.add(currentRoot)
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

function LikeC4Mount({ navigationState, layoutGroupId }) {
  const { Model, payload } = navigationState
  const [viewId, setViewId] = useState(payload.viewId)
  const [viewVariant, setViewVariant] = useState(payload.dynamicViewVariant)
  const viewInfo = Model.views.get(viewId)
  const viewType = viewInfo?.type

  function onNavigateTo(nextViewId) {
    const nextView = Model.views.get(nextViewId)
    if (!nextView) return

    setViewId(nextViewId)
    setViewVariant(nextView.type === 'dynamic' ? nextView.variant : undefined)
  }

  const likeC4 = React.createElement(Model.ReactLikeC4, {
    viewId,
    onNavigateTo,
    dynamicViewVariant: viewType === 'dynamic' ? viewVariant : undefined,
    enableDynamicViewWalkthrough: viewType === 'dynamic',
    enableElementDetails: true,
    enableRelationshipDetails: true,
    controls: true,
    pannable: true,
    zoomable: true,
    showNavigationButtons: true,
    injectFontCss: false,
    fitView: true,
    style: { width: '100%', height: '100%' },
  })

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
