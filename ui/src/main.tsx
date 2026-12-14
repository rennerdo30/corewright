import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { App } from './App'
import { applyAccent } from './appearance'
import './styles.css'
import './styles-r2.css'
import './styles-r3.css'
import './styles-r4.css'
import './styles-updates.css'
import './styles-r5.css'
import './styles-history.css'

if (window.__COREWRIGHT__?.perf)
  window.chrome?.webview?.postMessage({ type: 'perf', mark: window.__COREWRIGHT__?.initial?.system ? 'js_main_start_hydrated' : 'js_main_start_cold' })
applyAccent()

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
)
if (window.__COREWRIGHT__?.perf)
  window.chrome?.webview?.postMessage({ type: 'perf', mark: 'react_render_called' })
