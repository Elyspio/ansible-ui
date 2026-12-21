FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute
USER root
RUN apt-get update && apt-get install -y --no-install-recommends ansible-core git python3-cryptography && rm -rf /var/lib/apt/lists/*
COPY smoke.py /smoke.py
ENTRYPOINT ["python3", "/smoke.py"]
