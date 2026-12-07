import type { Config } from "tailwindcss";

// Brand palette: deep blue primary on a light workspace with a navy chrome.
const brand = {
  50: "#eef4ff",
  100: "#dbe7ff",
  200: "#b9d0fe",
  300: "#8db2fb",
  400: "#4f86f0",
  500: "#1f6fe5",
  600: "#0052cc",
  700: "#0044ab",
  800: "#00388c",
  900: "#0a2e6e",
  950: "#0a1628",
};

const config: Config = {
  content: ["./src/**/*.{js,ts,jsx,tsx,mdx}"],
  theme: {
    extend: {
      colors: {
        sky: brand,
        brand,
        navy: { DEFAULT: "#0a1628", 800: "#0f1f38", 700: "#16294a" },
      },
      fontFamily: {
        sans: ["var(--font-archivo)", "ui-sans-serif", "system-ui", "sans-serif"],
      },
    },
  },
  plugins: [],
};

export default config;
