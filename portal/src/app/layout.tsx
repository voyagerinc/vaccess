import type { Metadata } from "next";
import "./globals.css";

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
    <html lang="en">
      <body className="min-h-screen bg-slate-950 text-slate-100 antialiased">
        {children}
      </body>
    </html>
  );
}
