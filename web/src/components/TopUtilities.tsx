import React from 'react';
import { Globe, Moon, Sun } from 'lucide-react';
import { useI18n, type Locale } from '../i18n/translations';

interface TopUtilitiesProps {
  darkTheme: boolean;
  onToggleTheme: () => void;
}

export const TopUtilities: React.FC<TopUtilitiesProps> = ({ darkTheme, onToggleTheme }) => {
  const { locale, setLocale } = useI18n();

  return (
    <div style={{ display: 'inline-flex', alignItems: 'center', gap: 6 }}>
      <div style={{ display: 'inline-flex', alignItems: 'center', gap: 4 }}>
        <Globe size={14} color="var(--text-muted)" />
        <select
          className="select"
          style={{ width: 'auto', padding: '5px 8px', fontSize: 12 }}
          value={locale}
          onChange={(e) => setLocale(e.target.value as Locale)}
          aria-label="Language"
          data-testid="locale-select"
        >
          <option value="zh-CN">中文</option>
          <option value="en-US">English</option>
          <option value="ja-JP">日本語</option>
        </select>
      </div>
      <button
        className="btn btn-icon"
        onClick={onToggleTheme}
        title={darkTheme ? 'Light Mode' : 'Dark Mode'}
        aria-label="Toggle theme"
        data-testid="theme-toggle"
      >
        {darkTheme ? <Sun size={15} /> : <Moon size={15} />}
      </button>
    </div>
  );
};
