import type { NextConfig } from "next";
const nextConfig: NextConfig = { poweredByHeader: false, serverExternalPackages: ["mssql", "tedious"], output: "standalone", reactStrictMode: true };
export default nextConfig;

