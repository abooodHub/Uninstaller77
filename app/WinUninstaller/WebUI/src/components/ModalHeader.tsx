import type { ReactNode } from 'react'
import { X } from 'lucide-react'

declare const __APP_VERSION__: string

export function ModalHeader({ icon, title, close, closeLabel }: { icon: ReactNode; title: string; close?: () => void; closeLabel: string }) {
  return (
    <header className="modal-header">
      <div className="modal-title-icon">{icon}</div>
      <div><h2>{title}</h2><span>Uninstaller 77 {__APP_VERSION__}</span></div>
      {close && <button className="icon-button" onClick={close} aria-label={closeLabel}><X size={18} /></button>}
    </header>
  )
}
