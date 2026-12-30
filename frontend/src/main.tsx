import { Component, type ReactNode } from 'react'
import { createRoot } from 'react-dom/client'
import '@fontsource-variable/geist'
import { Landing } from './landing'
import './style.css'

class AppErrorBoundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false }

  static getDerivedStateFromError() { return { failed: true } }

  render() {
    if (!this.state.failed) return this.props.children
    return <main className="empty" role="alert">
      <h1>WindOcean couldn’t display this page</h1>
      <button className="button primary" onClick={() => window.location.reload()}>Reload page</button>
    </main>
  }
}

createRoot(document.getElementById('root')!).render(<AppErrorBoundary><Landing /></AppErrorBoundary>)
