FROM node:26-alpine
WORKDIR /app
# package.json makes the scripts ES modules; there are no dependencies.
COPY package.json *.js ./
CMD ["node", "index.js"]
