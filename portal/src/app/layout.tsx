import type { Metadata } from "next";
import { Archivo } from "next/font/google";
import "./globals.css";

const archivo = Archivo({ subsets: ["latin"], variable: "--font-archivo", display: "swap" });

export const metadata: Metadata = {
  title: "Voyager Remote Access — Admin Portal",
  description: "Secure remote RDP connectivity and private overlay administration",
};

export default function RootLayout({
  children,
}: Readonly<{
  children: React.ReactNode;
}>) {
  return (
    <html lang="en" className={archivo.variable}>
      <body className="min-h-screen bg-[#f5f7fb] text-slate-900 font-sans antialiased">
        {children}
      </body>
    </html>
  );
}
