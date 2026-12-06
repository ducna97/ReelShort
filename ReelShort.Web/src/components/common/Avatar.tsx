import { useState } from 'react';

interface AvatarProps {
  src?: string | null;
  fallbackSrc: string;
  alt?: string;
  className?: string;
}

const INLINE_FALLBACK_AVATAR =
  'data:image/svg+xml;utf8,%3Csvg%20xmlns%3D%22http%3A%2F%2Fwww.w3.org%2F2000%2Fsvg%22%20viewBox%3D%220%200%2080%2080%22%3E%3Ccircle%20cx%3D%2240%22%20cy%3D%2240%22%20r%3D%2240%22%20fill%3D%22%23262936%22%2F%3E%3Ccircle%20cx%3D%2240%22%20cy%3D%2231%22%20r%3D%2214%22%20fill%3D%22%239aa0b4%22%2F%3E%3Cpath%20d%3D%22M16%2070c3-14%2012-21%2024-21s21%207%2024%2021%22%20fill%3D%22%239aa0b4%22%2F%3E%3C%2Fsvg%3E';

export default function Avatar({ src, fallbackSrc, alt = '', className }: AvatarProps) {
  const [failedPrimarySrc, setFailedPrimarySrc] = useState<string | null>(null);
  const [failedFallbackSrc, setFailedFallbackSrc] = useState<string | null>(null);

  const trimmedSrc = src?.trim() ?? '';
  const trimmedFallback = fallbackSrc.trim();

  const usePrimary = Boolean(trimmedSrc) && failedPrimarySrc !== trimmedSrc;
  const useFallback =
    !usePrimary &&
    Boolean(trimmedFallback) &&
    failedFallbackSrc !== trimmedFallback &&
    trimmedFallback !== failedPrimarySrc;

  const resolvedSrc = usePrimary
    ? trimmedSrc
    : useFallback
      ? trimmedFallback
      : INLINE_FALLBACK_AVATAR;

  const handleError = () => {
    if (usePrimary) {
      setFailedPrimarySrc(trimmedSrc);
    } else if (useFallback) {
      setFailedFallbackSrc(trimmedFallback);
    }
  };

  return (
    <img
      className={className}
      src={resolvedSrc}
      alt={alt}
      referrerPolicy="no-referrer"
      onError={handleError}
    />
  );
}
