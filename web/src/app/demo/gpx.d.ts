/** GPX route files, imported as text (`with { loader: 'text' }`). */
declare module '*.gpx' {
  const text: string;
  export default text;
}
