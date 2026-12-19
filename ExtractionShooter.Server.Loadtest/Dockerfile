FROM grafana/k6:latest
WORKDIR /scripts
COPY . .
ENTRYPOINT ["k6", "run", "scenario.js"]
