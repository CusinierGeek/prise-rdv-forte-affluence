import type { Metadata } from "next";
import "./globals.css";

export const metadata: Metadata = {
  title: "Entrevues de la rentrée",
  description: "Réservation d'entrevues à forte affluence — démo",
};

export default function RootLayout({ children }: Readonly<{ children: React.ReactNode }>) {
  return (
    <html lang="fr-CA">
      <body>{children}</body>
    </html>
  );
}
